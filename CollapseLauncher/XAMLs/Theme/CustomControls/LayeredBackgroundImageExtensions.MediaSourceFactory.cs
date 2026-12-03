#if !THESANDBOX_NO_FFMPEG
using FFmpegInteropX;
#endif
using Hi3Helper.Data;
using Hi3Helper.Win32.WinRT.WindowsStream;
using Microsoft.UI;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
// ReSharper disable InconsistentNaming
// ReSharper disable AccessToDisposedClosure
// ReSharper disable AccessToModifiedClosure
// ReSharper disable IdentifierTypo

#nullable enable
namespace CollapseLauncher.XAMLs.Theme.CustomControls;

internal static partial class LayeredBackgroundImageExtensions
{
    internal static
#if !THESANDBOX_NO_FFMPEG
        async
#endif
        Task<(MediaPlayer? MediaPlayer, IDisposable? DecoderLease)>
        GetMediaSourceAsync(
            object?           source,
            bool              useFFmpeg,
            VideoDecoderMode  ffmpegDecoderMode,
            WindowId          windowId,
            bool              isAutoPlay,
            bool              isMuted,
            Action?           onMediaOpened  = null,
            Action?           onMediaFailed  = null,
            TimeSpan          lastOpenedTime = default,
            CancellationToken token          = default)
    {
        if (token.IsCancellationRequested)
#if THESANDBOX_NO_FFMPEG
            return Task.FromResult<(MediaPlayer?, IDisposable?)>((null, null));
#else
            return (null, null);
#endif

        MediaPlayer? mediaPlayer = new()
        {
            IsLoopingEnabled          = true,
            IsVideoFrameServerEnabled = true,
            IsMuted                   = isMuted,
            CommandManager            = { IsEnabled = false },
            AutoPlay                  = isAutoPlay,
            Volume                    = 0
        };

        if (onMediaOpened != null)
            mediaPlayer.MediaOpened += MediaPlayerOnMediaOpened;

        if (onMediaFailed != null)
            mediaPlayer.MediaFailed += MediaPlayerOnMediaFailed;

        IMediaPlaybackSource? mediaPlaybackSource = null;
#if !THESANDBOX_NO_FFMPEG
        FFmpegMediaSource? ffmpegMediaSource = null;
#endif

        try
        {
#if THESANDBOX_NO_FFMPEG
            mediaPlaybackSource = CreateMediaSourceFromMFTAsync(source);
#else
            mediaPlaybackSource = !useFFmpeg ? CreateMediaSourceFromMFTAsync(source) : null;

            if (useFFmpeg)
            {
                MediaSourceConfig ffmpegConfig = new()
                {
                    Video =
                    {
                        MaxDecoderThreads = (uint)Environment.ProcessorCount,
                        VideoDecoderMode  = ffmpegDecoderMode
                    },
                    General =
                    {
                        ReadAheadBufferEnabled  = true,
                        ReadAheadBufferDuration = TimeSpan.FromSeconds(15)
                    }
                };

                if (token.IsCancellationRequested)
                    return (null, null);

                switch (source)
                {
                    case IRandomAccessStream or Stream:
                    {
                        IRandomAccessStream? randomStream = source as IRandomAccessStream;
                        randomStream ??= (source as Stream)?.AsRandomAccessStream(true, true);

                        ffmpegMediaSource = await FFmpegMediaSource.CreateFromStreamAsync(randomStream, ffmpegConfig, windowId.Value);
                        break;
                    }
                    case Uri sourceAsUri:
                    case string sourceUriAsString when Uri.TryCreate(sourceUriAsString, UriKind.Absolute, out sourceAsUri!):
                    {
                        if (sourceAsUri.IsFile)
                        {
                            string fullyQualifiedPath = sourceAsUri.LocalPath.GetFullyQualifiedPath();
                            ffmpegMediaSource = await FFmpegMediaSource.CreateFromFileAsync(fullyQualifiedPath, ffmpegConfig, windowId.Value);
                        }
                        else
                        {
                            ffmpegMediaSource = await FFmpegMediaSource.CreateFromUriAsync(sourceAsUri.ToString(), ffmpegConfig, windowId.Value);
                        }
                        break;
                    }
                }

                if (ffmpegMediaSource != null)
                {
                    mediaPlaybackSource = ffmpegMediaSource.CreateMediaPlaybackItem(lastOpenedTime);
                }
            }

#endif
            if (mediaPlaybackSource != null)
            {
                mediaPlayer.Source = mediaPlaybackSource;
            }
        }
        finally
        {
            if (mediaPlaybackSource == null)
            {
                mediaPlayer.Dispose();
                mediaPlayer = null;
            }
        }

#if THESANDBOX_NO_FFMPEG
        return Task.FromResult<(MediaPlayer?, IDisposable?)>((mediaPlayer, null));
#else
        return (mediaPlayer, ffmpegMediaSource);
#endif

        void MediaPlayerOnMediaOpened(MediaPlayer sender, object args)
        {
            mediaPlayer.MediaOpened -= MediaPlayerOnMediaOpened;
            mediaPlayer.MediaFailed -= MediaPlayerOnMediaFailed;
            onMediaOpened?.Invoke();
        }

        void MediaPlayerOnMediaFailed(MediaPlayer sender, object args)
        {
            mediaPlayer.MediaOpened -= MediaPlayerOnMediaOpened;
            mediaPlayer.MediaFailed -= MediaPlayerOnMediaFailed;
            onMediaFailed?.Invoke();
        }
    }

    private static MediaSource? CreateMediaSourceFromMFTAsync(object? source)
    {
        try
        {
            if (source is IRandomAccessStream or Stream)
            {
                IRandomAccessStream? randomStream = source as IRandomAccessStream;
                randomStream ??= (source as Stream)?.AsRandomAccessStream(true, true);

                return MediaSource.CreateFromStream(randomStream, null);
            }

            if (source is Uri sourceAsUri ||
                (source is string sourceUriAsString &&
                 Uri.TryCreate(sourceUriAsString, UriKind.Absolute, out sourceAsUri!)))
            {
                return MediaSource.CreateFromUri(sourceAsUri);
            }

            if (source is string sourceAsString)
            {
                sourceAsString = sourceAsString.GetFullyQualifiedPath();
                if (Uri.TryCreate(sourceAsString, UriKind.Absolute, out Uri? localPathUri))
                {
                    return MediaSource.CreateFromUri(localPathUri);
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }
}
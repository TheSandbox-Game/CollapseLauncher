using SharpHPatchZ;
using SharpHPatchZ.Header;
using SharpHPatchZ.Header.Metadata;
using TheSandbox.Distribution.Contracts;

namespace TheSandbox.Plugin.Installation;

internal sealed class SharpHdiffPatchApplier : IInstallationPatchApplier
{
    private const string SupportedProfile = "hdiffpatch-v5.1.3-hdiff13-zlib6-w15-s64-p1";
    private const long MaximumFileBytes = 512L << 20;
    private const long MaximumSectionBytes = 256L << 20;
    private static readonly TimeSpan ApplyTimeout = TimeSpan.FromMinutes(2);

    public bool Supports(ManifestPatch patch) => patch.PatchFormat == "hdiff13" && patch.GeneratorProfile == SupportedProfile &&
        patch.SourceSize is > 0 and <= MaximumFileBytes && patch.TargetSize is > 0 and <= MaximumFileBytes &&
        patch.PatchSize is > 0 and <= MaximumFileBytes;

    public async Task<bool> TryApplyAsync(ManifestPatch patch, string source, string patchObject, string output,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Supports(patch))
            return false;
        if (File.Exists(output))
            throw new IOException("HDiffPatch requires a new staging output path.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ApplyTimeout);
        CancellationToken deadline = timeout.Token;
        try
        {
            using (var stream = File.OpenRead(patchObject))
            {
                var header = new byte[13];
                if (stream.Length != patch.PatchSize ||
                    await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, deadline).ConfigureAwait(false) != header.Length ||
                    !header.AsSpan().SequenceEqual("HDIFF13&zlib\0"u8))
                    return false;
            }

            HDiffInfo info = await HPatch.CreateInstanceAsync(patchObject, deadline).ConfigureAwait(false);
            try
            {
                if (!HasBoundedMetadata(ref info, patch))
                    return false;

                var options = PatchOptions.OptimizeForHDD;
                options.ParallelThreads = 1;
                options.ReaderBufferSize = 64 * 1024;
                options.PatchWorkerBufferSize = 1024 * 1024;
                options.CopyBufferSize = 16 * 1024;
                PatchResult result = await HPatch.PatchAsync(info, patchObject, source, output, options: options,
                    progressCallback: (processed, _, _) =>
                    {
                        if (processed > patch.TargetSize)
                            timeout.Cancel();
                    }, token: deadline).ConfigureAwait(false);

                deadline.ThrowIfCancellationRequested();
                if (result.Exception is { } error)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
                return result.IsSuccessful;
            }
            finally { info.Dispose(); }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or NotSupportedException or
            InvalidOperationException or ArgumentException or OverflowException)
        {
            token.ThrowIfCancellationRequested();
            return false;
        }
    }

    private static unsafe bool HasBoundedMetadata(ref HDiffInfo info, ManifestPatch patch) =>
        HPatch.TryGetPatchMetadata(ref info, out var metadata) &&
        metadata.DiffOldSize == patch.SourceSize && metadata.DiffNewSize == patch.TargetSize &&
        metadata.DiffDataOffset >= 0 && metadata.DiffDataOffset < patch.PatchSize &&
        metadata.CoverDataCount >= 0 && metadata.CoverDataCount <= patch.TargetSize &&
        IsBoundedSection(metadata.CoverDataSizeP, patch.PatchSize) &&
        IsBoundedSection(metadata.RleControlDataSizeP, patch.PatchSize) &&
        IsBoundedSection(metadata.RleCodeDataSizeP, patch.PatchSize) &&
        IsBoundedSection(metadata.NewDiffDataSizeP, patch.PatchSize);

    private static unsafe bool IsBoundedSection(ChunkSizeInfo* section, long patchSize) =>
        section is not null && section->Size is >= 0 and <= MaximumSectionBytes &&
        section->CompressedSize >= 0 && section->CompressedSize <= patchSize;
}

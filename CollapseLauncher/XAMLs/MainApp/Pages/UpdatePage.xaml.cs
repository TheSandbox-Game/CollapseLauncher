using CollapseLauncher.Helper;
using CollapseLauncher.Helper.StreamUtility;
using CollapseLauncher.Helper.Update;
using CollapseLauncher.Statics;
using CommunityToolkit.Labs.WinUI.Labs.MarkdownTextBlock;
using Hi3Helper.Log;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.SentryHelper;
using Hi3Helper.Shared.Region;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Velopack;
using static CollapseLauncher.Dialogs.SimpleDialogs;
using static Hi3Helper.Shared.Region.LauncherConfig;

// ReSharper disable RedundantExtendsListEntry
// ReSharper disable AsyncVoidMethod
// ReSharper disable StringLiteralTypo

#nullable enable annotations

namespace CollapseLauncher.Pages
{
    public sealed partial class UpdatePage : Page
    {
        private readonly CancellationTokenSource _tokenSource    = new();
        private readonly MarkdownConfig          _markdownConfig = new();
        private CancellationTokenSource? _theSandboxDownload;

        public UpdatePage()
        {
            InitializeComponent();
            Loaded += LoadedAsyncRoutine;
            Unloaded += UpdatePage_Unloaded;
        }

        private void UpdatePage_Unloaded(object sender, RoutedEventArgs e)
        {
            _theSandboxDownload?.Cancel();
            if (LauncherProduct.IsTheSandbox) _tokenSource.Cancel();
            ChangeTitleDragArea.Change(DragAreaTemplate.Default);
        }

        private async void LoadedAsyncRoutine(object sender, RoutedEventArgs e)
        {
            ChangeTitleDragArea.Change(DragAreaTemplate.Full);

            string channelName = IsPreview ? Locale.Current.Lang?._Misc?.BuildChannelPreview : Locale.Current.Lang?._Misc?.BuildChannelStable;
            CurrentVersionLabel.Text = $"{LauncherUpdateHelper.LauncherCurrentVersionString}";

            if (LauncherUpdateHelper.AppUpdateVersionProp == null)
                throw new NullReferenceException("New version property in LauncherUpdateHelper.AppUpdateVersionProp should haven't be null!");

            if (LauncherUpdateHelper.AppUpdateVersionProp.Version.HasValue)
            {
                    GameVersion newUpdateVersion = LauncherUpdateHelper.AppUpdateVersionProp.Version.Value;
                    NewVersionLabel.Text = newUpdateVersion.VersionString;
            }

            UpdateChannelLabel.Text = channelName;
            AskUpdateCheckbox.IsChecked = GetAppConfigValue("DontAskUpdate").ToBoolNullable() ?? false;
            BuildTimestampLabel.Text = LauncherUpdateHelper.AppUpdateVersionProp?.TimeLocalTime?.ToString("f");

            await GetReleaseNote();

            try
            {
                if (!(LauncherUpdateHelper.AppUpdateVersionProp?.IsForceUpdate ?? false))
                    await WaitForCountdown();

                await StartUpdateRoutine();
            }
            catch (TaskCanceledException)
            {
                Logger.WriteLine("Update countdown has been cancelled!", LogType.Default, true);
            }
            catch (Exception ex)
            {
                ErrorSender.SendException(ex);
                Logger.WriteLine($"Update has failed!\r\n{ex}", LogType.Error, true);
            }
        }

        private async Task StartUpdateRoutine()
        {
            try
            {
                if (LauncherUpdateWatcher.IsMetered && !(LauncherUpdateHelper.AppUpdateVersionProp?.IsForceUpdate ?? false))
                {
                    switch (await Dialog_MeteredConnectionWarning())
                    {
                        case ContentDialogResult.Primary:
                            await _StartUpdateRoutine();
                            if (LauncherProduct.IsTheSandbox) return;
                            break;
                        case ContentDialogResult.None:
                            CancelUpdateCountdownBox.Visibility = Visibility.Collapsed;
                            UpdateCountdownPanel.Visibility = Visibility.Collapsed;
                            UpdateBox.Visibility = Visibility.Visible;
                            return;
                        case ContentDialogResult.Secondary:
                            if (LauncherProduct.IsTheSandbox)
                            {
                                RemindMeClick(new Button(), new RoutedEventArgs());
                                return;
                            }
                            break;
                        default:
                            throw new ArgumentOutOfRangeException();
                    }
                }

                await _StartUpdateRoutine();
            }
            catch (OperationCanceledException)
            {
                Logger.WriteLine("Update has been canceled!", LogType.Warning, true);
            }
            catch (Exception ex)
            {
                Logger.WriteLine($"Error occurred while updating the launcher!\r\n{ex}", LogType.Error, true);
                ErrorSender.SendException(ex);
                ForceInvokeUpdate = true;
                LauncherUpdateWatcher.GetStatus(new LauncherUpdateProperty { QuitFromUpdateMenu = true });
            }
        }

        private async Task _StartUpdateRoutine()
        {
            // Hide/Show progress
            UpdateCountdownPanel.Visibility = Visibility.Collapsed;
            UpdateBox.Visibility = Visibility.Collapsed;
            CancelUpdateCountdownBox.Visibility = Visibility.Collapsed;
            AskUpdateCheckbox.Visibility = Visibility.Collapsed;
            UpdateProgressBox.Visibility = Visibility.Visible;

            // Start Update manager check routine
            await GetUpdateInformation();
        }

        private async Task GetUpdateInformation()
        {
            if (LauncherProduct.IsTheSandbox)
            {
                await ApplyTheSandboxUpdateAsync();
                return;
            }

            string channelName = IsPreview ? "Preview" : "Stable";

            Updater updater = new Updater(channelName.ToLower());
            updater.UpdaterProgressChanged += Updater_UpdaterProgressChanged;
            updater.UpdaterStatusChanged += Updater_UpdaterStatusChanged;

            UpdateInfo updateInfo = await updater.StartCheck();

            if (!await updater.StartUpdate(updateInfo))
            {
                RemindMeClick(new Button(), new RoutedEventArgs());
                return;
            }
            await updater.FinishUpdate();
        }

        private async Task ApplyTheSandboxUpdateAsync()
        {
            using var updater = LauncherUpdateHelper.OpenTheSandboxUpdater();
            if (updater == null || LauncherUpdateHelper.TheSandboxRelease is not { } release)
            {
                RemindMeClick(new Button(), new RoutedEventArgs());
                return;
            }

            if (_theSandboxDownload != null) return;
            using var cancellation = new CancellationTokenSource();
            _theSandboxDownload = cancellation;
            try
            {
                string? gameDirectory = GamePropertyVault.GetCurrentGameProperty().GameVersion?.GameDirPath;
                await updater.ApplyAsync(release, percent => DispatcherQueue?.TryEnqueue(() =>
                {
                    progressBar.IsIndeterminate = false;
                    progressBar.Value = percent;
                }), cancellation.Token, gameDirectory, AppGameFolder, AppDataFolder);
            }
            finally { _theSandboxDownload = null; }
        }

        private async Task WaitForCountdown()
        {
            CancelUpdateCountdownBox.Visibility = Visibility.Visible;
            UpdateCountdownPanel.Visibility = Visibility.Visible;
            int maxCount = 10;
            while (maxCount > 0)
            {
                UpdateCountdownText.Text = string.Format(Locale.Current.Lang?._UpdatePage?.UpdateCountdownMessage1 ?? "", maxCount);
                await Task.Delay(1000, _tokenSource.Token);
                maxCount--;
            }
        }

        private async Task GetReleaseNote()
        {
            if (LauncherProduct.IsTheSandbox)
            {
                ReleaseNotesBox.Text = LauncherUpdateHelper.TheSandboxRelease?.Manifest.Notes ?? "";
                return;
            }

            ReleaseNotesBox.Text = Locale.Current.Lang?._UpdatePage?.LoadingRelease ?? "";

            try
            {
                await using Stream networkStream = await FallbackCDNUtil.TryGetCDNFallbackStream($"changelog_{(IsPreview ? "preview" : "stable")}.md", token: _tokenSource.Token);
                ReleaseNotesBox.Text = await networkStream.ReadAsStringAsync(_tokenSource.Token);
            }
            catch (Exception ex)
            {
                await SentryHelper.ExceptionHandlerAsync(ex);
                ReleaseNotesBox.Text = string.Format(Locale.Current.Lang?._UpdatePage?.LoadingReleaseFailed ?? "", ex);
            }
        }

        private void AskUpdateToggle(object sender, RoutedEventArgs e)
        {
            bool askForUpdateLater = ((CheckBox)sender).IsChecked ?? false;
            SetAndSaveConfigValue("DontAskUpdate", askForUpdateLater);
        }

        private async void DoUpdateClick(object sender, RoutedEventArgs e)
        {
            await StartUpdateRoutine();
        }

        private void CancelCountdownClick(object sender, RoutedEventArgs e)
        {
            _tokenSource.Cancel();
            ((Button)sender).Visibility = Visibility.Collapsed;
            UpdateCountdownPanel.Visibility = Visibility.Collapsed;
            UpdateBox.Visibility = Visibility.Visible;
        }

        private void RemindMeClick(object sender, RoutedEventArgs e)
        {
            _tokenSource.Cancel();
            ForceInvokeUpdate = true;
            LauncherUpdateWatcher.GetStatus(new LauncherUpdateProperty { QuitFromUpdateMenu = true });
        }

        private void Updater_UpdaterStatusChanged(object sender, Updater.UpdaterStatus e)
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                Status.Text = e.Status;
                GameVersion? version = e.Newver;
                NewVersionLabel.Text = version?.ToString();
            });
        }

        private void Updater_UpdaterProgressChanged(object sender, Updater.UpdaterProgress e)
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                progressBar.IsIndeterminate = false;
                progressBar.Value = e.ProgressPercentage;
                TimeEstimation.Text = string.Format(Locale.Current.Lang?._Misc?.TimeRemainHMSFormat ?? "", e.TimeLeft);
            });
        }
    }
}

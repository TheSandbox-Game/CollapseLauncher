using System;
using System.Threading;
using System.Threading.Tasks;
using CollapseLauncher.Plugins;
using Hi3Helper.Log;
using Microsoft.UI.Xaml;

namespace CollapseLauncher.Pages;

#nullable enable

public partial class HomePage
{
    private CancellationTokenSource? _theSandboxNewsRefresh;

    private void StartTheSandboxNewsRefresh()
    {
        if (CurrentGameLauncherApi is not PluginLauncherApiWrapper { UsesTheSandboxNews: true } api) return;
        StopTheSandboxNewsRefresh();
        var refresh = CancellationTokenSource.CreateLinkedTokenSource(PageToken.Token);
        _theSandboxNewsRefresh = refresh;
        _ = RefreshTheSandboxNewsAsync(api, refresh);
    }

    private void StopTheSandboxNewsRefresh()
    {
        var refresh = _theSandboxNewsRefresh;
        _theSandboxNewsRefresh = null;
        refresh?.Cancel();
    }

    private async Task RefreshTheSandboxNewsAsync(PluginLauncherApiWrapper api, CancellationTokenSource refresh)
    {
        try
        {
            await api.RefreshTheSandboxNewsAsync(refresh.Token);
            if (refresh.IsCancellationRequested || _theSandboxNewsRefresh != refresh) return;

            Bindings.Update();
            bool visible = IsCarouselPanelAvailable || IsNewsPanelAvailable;
            ImageCarouselPipsPager.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            ShowEventsPanelToggle.IsEnabled = visible;
            ScaleUpEventsPanelToggle.IsEnabled = visible;
        }
        catch (Exception error) when (refresh.IsCancellationRequested || error is OperationCanceledException) { }
        catch (Exception error)
        {
            Logger.WriteLine($"Unable to update TheSandbox news ({error.GetType().Name}).", LogType.Warning, true);
        }
        finally
        {
            if (_theSandboxNewsRefresh == refresh) _theSandboxNewsRefresh = null;
            // Release the Plugin SDK's cancellation registration on completion as well as on navigation.
            refresh.Cancel();
            refresh.Dispose();
        }
    }
}

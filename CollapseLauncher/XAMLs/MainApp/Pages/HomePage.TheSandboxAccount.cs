using System;
using System.Threading;
using System.Threading.Tasks;
using CollapseLauncher.Dialogs;
using CollapseLauncher.Extension;
using CollapseLauncher.Helper;
using CollapseLauncher.XAMLs.Theme.ContentDialog;
using Hi3Helper.Shared.Region;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TheSandbox.Plugin.Authentication;

namespace CollapseLauncher.Pages;

#nullable enable

public partial class HomePage
{
    private void InitializeTheSandboxAccount()
    {
        if (!LauncherProduct.IsTheSandbox)
            return;

        TheSandboxAccountButton.Content = AccountText("Аккаунт", "Account");
        TheSandboxAccountButton.Visibility = Visibility.Visible;
    }

    private async void TheSandboxAccount_Click(object sender, RoutedEventArgs e)
    {
        if (!LauncherProduct.IsTheSandbox || !TheSandboxAccountButton.IsEnabled)
            return;

        TheSandboxAccountButton.IsEnabled = false;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(PageToken.Token);
        try
        {
            LauncherAuthSession? session = await TheSandboxLauncherAccount.GetSessionAsync(lifetime.Token);
            if (session is null)
            {
                await SimpleDialogs.SpawnDialog(AccountText("Аккаунт TheSandbox", "TheSandbox account"),
                    AccountText("Проверьте auth.json рядом с лаунчером или войдите в игре.",
                        "Check auth.json next to the launcher or sign in inside the game."),
                    this, AccountText("Закрыть", "Close"));
                return;
            }

            await ShowTheSandboxAccountDialogAsync(session, lifetime);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            lifetime.Cancel();
            TheSandboxAccountButton.IsEnabled = true;
        }
    }

    private async Task ShowTheSandboxAccountDialogAsync(LauncherAuthSession session, CancellationTokenSource lifetime)
    {
        LauncherAuthenticationState? active = session.Current;
        var login = new TextBox { Header = AccountText("Логин", "Login"), MaxLength = 32 };
        var password = new PasswordBox { Header = AccountText("Пароль", "Password"), MaxLength = 128 };
        var remember = new CheckBox
        {
            Content = AccountText("Запомнить аккаунт", "Remember account"),
            IsChecked = active?.IsRemembered == true
        };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var currentAccount = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(currentAccount);
        content.Children.Add(login);
        content.Children.Add(password);
        content.Children.Add(remember);
        content.Children.Add(status);

        var dialog = new ContentDialogCollapse(ContentDialogTheme.Informational)
        {
            XamlRoot = XamlRoot,
            Style = UIElementExtensions.GetApplicationResource<Style>("CollapseContentDialogStyle"),
            Title = AccountText("Аккаунт TheSandbox", "TheSandbox account"),
            Content = content,
            CloseButtonText = AccountText("Закрыть", "Close"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false
        };

        bool working = false;
        void UpdateAccount()
        {
            var account = session.Current?.Account;
            currentAccount.Visibility = account is null ? Visibility.Collapsed : Visibility.Visible;
            currentAccount.Text = account is null ? string.Empty :
                AccountText("Текущий аккаунт", "Current account") + " · " + account.Login;
            dialog.PrimaryButtonText = account is null
                ? AccountText("Войти", "Sign in")
                : AccountText("Сменить аккаунт", "Switch account");
            dialog.SecondaryButtonText = account is null ? string.Empty : AccountText("Выйти", "Sign out");
        }

        void UpdateButton()
        {
            dialog.IsPrimaryButtonEnabled = !working && login.Text.Trim().Length >= 3 && password.Password.Length > 0;
            dialog.IsSecondaryButtonEnabled = !working;
        }
        login.TextChanged += (_, _) => UpdateButton();
        password.PasswordChanged += (_, _) => UpdateButton();
        dialog.Closed += (_, _) => lifetime.Cancel();
        UpdateAccount();
        _ = UpdateAfterRestoreAsync();

        async Task UpdateAfterRestoreAsync()
        {
            try
            {
                await TheSandboxLauncherAccount.Restoration.WaitAsync(lifetime.Token);
                UpdateAccount();
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }

        void ShowStatus(string message)
        {
            status.Text = message;
            status.Visibility = Visibility.Visible;
        }

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (working)
                return;

            var deferral = args.GetDeferral();
            try
            {
                working = true;
                string secret = password.Password;
                password.Password = string.Empty;
                UpdateButton();
                status.Visibility = Visibility.Collapsed;
                var signedIn = await session.SignInAsync(login.Text.Trim(), secret, remember.IsChecked == true, lifetime.Token);
                if (remember.IsChecked == true && !signedIn.IsRemembered)
                {
                    ShowStatus(AccountText("Вход выполнен. Аккаунт не удалось запомнить на этом компьютере.",
                        "Signed in. The account could not be remembered on this computer."));
                    return;
                }
                args.Cancel = false;
            }
            catch (LauncherAuthException ex)
            {
                ShowStatus(AccountErrorText(ex));
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            finally
            {
                working = false;
                UpdateAccount();
                UpdateButton();
                deferral.Complete();
            }
        };

        dialog.SecondaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (working)
                return;

            var deferral = args.GetDeferral();
            try
            {
                working = true;
                UpdateButton();
                await session.SignOutAsync(lifetime.Token);
                args.Cancel = false;
            }
            catch (LauncherAuthException ex) when (session.Current is null && ex.Code != "saved_session_unavailable")
            {
                // The in-memory and remembered session were cleared even if the server could not be reached.
                args.Cancel = false;
            }
            catch (LauncherAuthException ex)
            {
                ShowStatus(AccountErrorText(ex));
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            finally
            {
                working = false;
                UpdateAccount();
                UpdateButton();
                deferral.Complete();
            }
        };

        await dialog.QueueAndSpawnDialog();
    }

    private static string AccountErrorText(LauncherAuthException error) => error.Code switch
    {
        "invalid_credentials" => AccountText("Неверный логин или пароль.", "Incorrect login or password."),
        "try_again_later" => AccountText("Слишком много попыток. Попробуйте позже.", "Too many attempts. Try again later."),
        "saved_session_unavailable" => AccountText("Не удалось обновить сохранённую сессию.", "The saved session could not be changed."),
        _ => AccountText("Не удалось связаться с сервером авторизации. Можно войти в игре.",
            "Could not reach the authentication server. You can sign in inside the game.")
    };

    private static string AccountText(string russian, string english) =>
        LauncherConfig.GetAppConfigValue("AppLanguage").ToString()?.StartsWith("ru", StringComparison.OrdinalIgnoreCase) == true
            ? russian : english;
}

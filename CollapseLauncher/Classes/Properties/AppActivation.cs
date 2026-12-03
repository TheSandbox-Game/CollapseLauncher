using CollapseLauncher.Helper.Update;
using Hi3Helper.Log;
using Hi3Helper.Shared.Region;
using Microsoft.Win32;
using Microsoft.Windows.AppLifecycle;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Windows.ApplicationModel.Activation;
using static CollapseLauncher.InnerLauncherConfig;
using static Hi3Helper.Shared.Region.LauncherConfig;
// ReSharper disable GrammarMistakeInComment

namespace CollapseLauncher
{
    public static partial class AppActivation
    {
        [GeneratedRegex("""[\"].+?[\"]|[^ ]+""", RegexOptions.NonBacktracking, 10000)]
        internal static partial Regex MatchDoubleOrEscapedQuote();

        public static void Enable()
        {
            AppInstance.GetCurrent().Activated += App_Activated;

            const string protocolName = LauncherProduct.ProtocolName;
            using RegistryKey userClasses = LauncherProduct.IsTheSandbox
                ? Registry.CurrentUser.CreateSubKey(@"Software\Classes", true)
                : null;
            RegistryKey classesRoot = LauncherProduct.IsTheSandbox
                ? userClasses ?? throw new InvalidOperationException("The launcher protocol could not open the current-user registry.")
                : Registry.ClassesRoot;
            using RegistryKey reg = classesRoot.OpenSubKey(protocolName + @"\shell\open\command");

            string launchCommand = LauncherProduct.IsTheSandbox
                ? $"\"{AppExecutablePath}\" \"%1\""
                : $"\"{AppExecutablePath}\" %1";
            if (reg?.GetValue("") is string registeredCommand && registeredCommand == launchCommand)
            {
                Logger.WriteLine("The protocol is already activated.");
                return;
            }

            Logger.WriteLine("Protocol does not exist or paths are different. Activating protocol...");

            using RegistryKey protocol = classesRoot.CreateSubKey(protocolName, true);
            protocol.SetValue("", LauncherProduct.DisplayName + " protocol");
            protocol.SetValue("URL Protocol", "");
            protocol.SetValue("Version", LauncherUpdateHelper.LauncherCurrentVersionString);

            using RegistryKey command = protocol.CreateSubKey(@"shell\open\command", true);

            command.SetValue("", launchCommand);
        }

        private static void App_Activated(object sender, AppActivationArguments e)
        {
            if (IsMultipleInstanceEnabled)
                return;
            if (e.Kind != ExtendedActivationKind.Launch)
                return;
            if (e.Data == null)
                return;

            var args = e.Data as ILaunchActivatedEventArgs;
            ArgumentParser.ResetRootCommand();
            m_arguments = new Arguments();

            // Matches anything that is between two \" or " and anything that is not a space.
            IEnumerable<string> splitArgs = MatchDoubleOrEscapedQuote()
                .Matches(args!.Arguments)
                .Select(x => x.Value.Trim('"'));

            ArgumentParser.ParseArguments(splitArgs.Skip(1).ToArray());

            if (m_arguments.StartGame != null)
            {
                m_mainPage?.OpenAppActivation();
            }
        }

        public static bool DecideRedirection()
        {
            AppActivationArguments args = AppInstance.GetCurrent().GetActivatedEventArgs();
            string key = LauncherProduct.IsTheSandbox ? $"{LauncherProduct.AppIdentity}.{m_appMode}" : m_appMode.ToString();
            AppInstance keyInstance = AppInstance.FindOrRegisterForKey(key);

            if (keyInstance.IsCurrent || IsMultipleInstanceEnabled)
            {
                return false;
            }

            keyInstance.RedirectActivationToAsync(args).GetAwaiter().GetResult();
            return true;
        }

        public static void Disable()
        {
            AppInstance.GetCurrent().Activated -= App_Activated;
        }
    }
}

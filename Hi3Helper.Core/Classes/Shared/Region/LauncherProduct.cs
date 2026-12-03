namespace Hi3Helper.Shared.Region;

public static class LauncherProduct
{
    public const string GameTitle = "TheSandbox";
    public const string GameRegion = "Default";
    public static string DefaultLanguage => IsTheSandbox ? "ru-RU" : "en-US";

#if THESANDBOX_PRODUCT
    public static bool IsTheSandbox => true;
    public const string DisplayName = "TheSandbox Launcher";
#if THESANDBOX_ACCEPTANCE_FIXTURE
    public const string AppIdentity = "TheSandbox.Launcher.Acceptance";
    public const string ProfileName = "TheSandboxLauncherAcceptance";
    public const string ProtocolName = "thesandbox-launcher-acceptance";
#else
    public const string AppIdentity = "TheSandbox.Launcher";
    public const string ProfileName = "TheSandboxLauncher";
    public const string ProtocolName = "thesandbox-launcher";
#endif
    public const string LogoPath = "Assets/TheSandbox/brand_mark.png";
    public const string LogoSmallPath = LogoPath;
    public const string DefaultBackgroundPath = "Assets/TheSandbox/forest_clearing.webp";
    public const string SupportIssuesUrl = "https://github.com/spark108/TheSandBox/issues";
#else
    public static bool IsTheSandbox => false;
    public const string DisplayName = "Collapse Launcher";
    public const string AppIdentity = "Collapse";
    public const string LogoPath = "Assets/CollapseLauncherLogo.png";
    public const string LogoSmallPath = "Assets/CollapseLauncherLogoSmall.png";
    public const string DefaultBackgroundPath = "";
    public const string SupportIssuesUrl = "https://github.com/CollapseLauncher/Collapse/issues";
    public const string ProfileName = "CollapseLauncher";
    public const string ProtocolName = "collapse";
#endif
}

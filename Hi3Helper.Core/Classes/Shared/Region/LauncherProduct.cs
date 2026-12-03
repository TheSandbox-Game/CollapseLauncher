namespace Hi3Helper.Shared.Region;

public static class LauncherProduct
{
    public const string GameTitle = "TheSandbox";
    public const string GameRegion = "Default";

#if THESANDBOX_PRODUCT
    public static bool IsTheSandbox => true;
    public const string DisplayName = "TheSandbox Launcher";
    public const string AppIdentity = "TheSandbox.Launcher";
    public const string ProfileName = "TheSandboxLauncher";
    public const string ProtocolName = "thesandbox-launcher";
#else
    public static bool IsTheSandbox => false;
    public const string DisplayName = "Collapse Launcher";
    public const string AppIdentity = "Collapse";
    public const string ProfileName = "CollapseLauncher";
    public const string ProtocolName = "collapse";
#endif
}

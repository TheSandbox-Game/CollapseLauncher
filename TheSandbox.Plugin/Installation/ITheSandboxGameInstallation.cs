using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace TheSandbox.Plugin.Installation;

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("27A05B80-F1D4-476E-85CC-33658F4FB9A0")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface ITheSandboxGameInstallation
{
    void IsDistributionConfigured(out int configured);

    void RefreshInstallationAsync(in Guid cancellation, out nint result);
    void VerifyInstallationAsync(in Guid cancellation, out nint result);
    void PrepareLaunchAsync(string directory, in Guid leaseId, in Guid cancellation, out nint result);
    void ReleaseLaunch(in Guid leaseId);
    void CancelInstallationRequest(in Guid request);
}

namespace LauncherVI;

internal enum InstallDecision { Ready, Install, VerifyOnly, VerifyOrRepair }

internal static class InstallPolicy
{
    internal static InstallDecision For(bool needsInstallation, bool retired, bool adopted) =>
        needsInstallation ? InstallDecision.Install :
        retired ? InstallDecision.VerifyOnly :
        adopted ? InstallDecision.VerifyOrRepair : InstallDecision.Ready;
}

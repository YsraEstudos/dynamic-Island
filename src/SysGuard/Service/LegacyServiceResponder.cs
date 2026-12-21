namespace SysGuard;

/// <summary>
/// Minimal control-channel answers for the retired SysGuard service. The blocking engine was replaced by
/// Dynamic Island + Rotina Blindada, but the installer, tray and CLI still use the pipe for readiness/status;
/// these answers keep that contract truthful without re-enabling hosts/DNS blocking.
/// </summary>
internal static class LegacyServiceResponder
{
    public static string Handle(string request)
    {
        if (string.IsNullOrWhiteSpace(request)) return "ERR EMPTY";

        string trimmed = request.Trim();
        int space = trimmed.IndexOf(' ');
        string command = (space < 0 ? trimmed : trimmed[..space]).ToUpperInvariant();
        return command switch
        {
            "PING" => "OK",
            "VERSION" => "OK " + AppInfo.Version,
            "STATUS" => "OK UNPROTECTED",
            "VPN" => "OK NONE",
            _ => "ERR UNSUPPORTED",
        };
    }
}

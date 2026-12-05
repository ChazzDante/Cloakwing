using System.Security.Principal;

namespace Cloakwing.Client;

/// <summary>The one transport between the host and its clients: a per-user named pipe.</summary>
public static class PipeNames
{
    /// <summary>Largest request or response accepted, in bytes.</summary>
    public const int MaxMessageBytes = 256 * 1024 * 1024;

    /// <summary>
    /// Empty for the real host. Tests set SA_INSTANCE (letters and digits) to run a second,
    /// separate host beside the installed one: it gets its own pipe and its own lock.
    /// </summary>
    public static string InstanceSuffix
    {
        get
        {
            string raw = Environment.GetEnvironmentVariable("SA_INSTANCE") ?? "";
            var clean = new System.Text.StringBuilder();
            foreach (char c in raw) if (char.IsLetterOrDigit(c) && clean.Length < 24) clean.Append(c);
            return clean.Length == 0 ? "" : "-" + clean;
        }
    }

    /// <summary>"Cloakwing-&lt;user SID&gt;": unique per account, no user name in it.</summary>
    public static string Current
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return "Cloakwing-" + (identity.User?.Value ?? Environment.UserName) + InstanceSuffix;
        }
    }
}

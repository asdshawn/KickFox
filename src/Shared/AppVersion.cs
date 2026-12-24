using System.Reflection;
using System.Runtime.CompilerServices;

// Single source of truth for the KickFox version.
// Compiled into every executable (KickFox, KickFoxService, Installer, Uninstaller, Updater).
// When releasing: bump the values below AND push a git tag "v" + Version (e.g. v1.2.1).
[assembly: AssemblyProduct("KickFox")]
[assembly: AssemblyCompany("asdshawn")]
[assembly: AssemblyCopyright("Copyright (c) 2026 asdshawn. MIT License.")]
[assembly: AssemblyVersion("1.3.0.0")]
[assembly: AssemblyFileVersion("1.3.0.0")]
[assembly: InternalsVisibleTo("KickFox.Tests")]

namespace KickFox
{
    public static class AppInfo
    {
        public const string Version = "1.3.0";
        public const string GitHubRepo = "asdshawn/KickFox";
        public const string UpdateAssetName = "Update.zip";
        public const string SignatureAssetName = "Update.zip.sig";
    }
}
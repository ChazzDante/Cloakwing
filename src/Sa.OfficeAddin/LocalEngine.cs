using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Cloakwing.Audit;
using Cloakwing.Document;
using Cloakwing.Engine;
using Cloakwing.Masking;
using Cloakwing.Model;
using Cloakwing.Service;

namespace Cloakwing.OfficeAddIn
{
    /// <summary>Loads the add-in's own libraries from its folder. Office has no config file for them.</summary>
    internal static class LibraryResolver
    {
        private static bool _installed;
        public static readonly string AddinDir = Path.GetDirectoryName(new Uri(typeof(LibraryResolver).Assembly.CodeBase).LocalPath);

        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
            {
                string file = Path.Combine(AddinDir, new AssemblyName(e.Name).Name + ".dll");
                return File.Exists(file) ? Assembly.LoadFrom(file) : null;
            };
        }
    }

    /// <summary>
    /// The fallback engine: the same request handler the host runs, here inside Office, with the
    /// rule packs and dictionaries only. No name model, no vault (masking is one-way and cannot be
    /// restored), audit entries kept in memory for the session.
    /// </summary>
    internal static class LocalEngine
    {
        private static readonly object Gate = new object();
        private static JsonRpcDispatcher _dispatcher;

        public static string Handle(string requestJson)
        {
            lock (Gate)
            {
                if (_dispatcher == null) _dispatcher = Create();
                return _dispatcher.Handle(JsonNode.Parse(requestJson)).ToJsonString();
            }
        }

        private static JsonRpcDispatcher Create()
        {
            string assets = FindAssets();
            if (assets == null)
                throw new InvalidOperationException("The rule packs were not found next to the add-in. Reinstall Cloakwing.");

            OfficeFormats.Register();
            var loader = new RulePackLoader();
            var packs = Directory.GetFiles(Path.Combine(assets, "rules"), "*.yaml")
                .OrderBy(p => p, StringComparer.Ordinal).Select(p => loader.Load(p)).ToList();
            var policy = new Policy
            {
                Name = "fallback-rules-only", Version = "1.0.0", AutoApproveRules = true,
                Fingerprint = RulePackLoader.Fingerprint(packs),
            };
            var engine = new MaskingEngine(packs, policy, new InMemoryVault(), new HashChainAuditLog(), assetBaseDir: assets);
            return new JsonRpcDispatcher(engine, policy, new ServiceInfo
            {
                NerEnabled = false,
                RulePacks = packs.Select(p => ((p.Name.Length > 0 ? p.Name : p.PackId) + " " + p.PackVersion).Trim()).ToList(),
                AuditMode = "In memory (fallback inside Office)",
                RulePackHash = policy.Fingerprint,
                VaultBacked = false,
                // The same free allowance and licence as the engine, so the fallback is no way around them.
                Licence = PlanApplies()
                    ? new Cloakwing.Licensing.LicenceManager(UserDataFolder.Resolve(),
                        b => System.Security.Cryptography.ProtectedData.Protect(b, null, System.Security.Cryptography.DataProtectionScope.CurrentUser),
                        b => System.Security.Cryptography.ProtectedData.Unprotect(b, null, System.Security.Cryptography.DataProtectionScope.CurrentUser))
                    : null,
            });
        }

        /// <summary>The plan applies to installed copies (and when tests ask for it), as in the engine.</summary>
        private static bool PlanApplies()
        {
            if (Environment.GetEnvironmentVariable("SA_ENFORCE_PLAN") == "1") return true;
            string programs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
            string dir = Path.GetFullPath(LibraryResolver.AddinDir);
            return dir.StartsWith(Path.Combine(programs, "Cloakwing"), StringComparison.OrdinalIgnoreCase)
                || File.Exists(Path.Combine(dir, "vault-guard.on"));
        }

        /// <summary>The folder that holds "rules" and "dict": the add-in's own, or the app folder.</summary>
        private static string FindAssets()
        {
            var candidates = new List<string> { LibraryResolver.AddinDir, Path.GetDirectoryName(LibraryResolver.AddinDir) };
            if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Cloakwing", "InstallDir", null) is string install)
                candidates.Add(install);
            return candidates.FirstOrDefault(d => d != null && Directory.Exists(Path.Combine(d, "rules")));
        }
    }
}

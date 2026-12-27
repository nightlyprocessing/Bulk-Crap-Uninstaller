// SPDX-License-Identifier: Apache-2.0
using System;
using System.Collections.Generic;
using System.Linq;
using UninstallTools.Lists;

namespace BCU_console
{
    // Keep the legacy bulk scheduler's retries, UI automation and cleanup out of this path.
    internal static class StrictUninstall
    {
        internal sealed record Registration(string Key, string Name, string Version, string Publisher,
            string View, bool Msi, bool Protected, string QuietCommand);

        internal sealed record Result(string RegistryKeyName, string DisplayName, string DisplayVersion,
            string RegistryView, string Installer, string Status, int? NativeExitCode, string Verification);

        internal sealed record Report(int SchemaVersion, bool DryRun, int ExitCode, string Error,
            IReadOnlyList<Result> Applications);

        internal interface IHost
        {
            Registration Lookup(string key);
            bool CanRunQuietly(Registration entry);
            int Execute(Registration entry);
            bool VerifyRemoved(Registration entry);
        }

        internal static Report RunCommand(string[] args)
        {
            bool preview = args.Length == 2 && (args[1].Equals("/N", StringComparison.OrdinalIgnoreCase) ||
                                                args[1].Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
            if (args.Length != 2 || (!preview && !args[1].Equals("/U", StringComparison.OrdinalIgnoreCase)))
                return Invalid(preview, "Expected uninstall-strict file.bcul (/N | /U)");

            UninstallList list;
            try
            {
                list = UninstallList.ReadFromFile(args[0]);
            }
            catch (Exception ex)
            {
                return Invalid(preview, "Cannot read uninstall list: " + ex.GetType().Name);
            }

            return Run(list, preview, new WindowsUninstallHost());
        }

        private static Report Invalid(bool preview, string error) =>
            new(1, preview, 87, error, Array.Empty<Result>());

        // UninstallList.TestEntry treats exclusion-only lists as an implicit match-all.
        // Validate the entire manifest before running even the first entry.
        private static string GetKey(Filter filter)
        {
            if (filter.Exclude || filter.ComparisonEntries == null)
                return null;

            string key = null;
            foreach (var condition in filter.ComparisonEntries)
            {
                if (condition == null) return null;
                if (!condition.Enabled) continue;
                if (condition.InvertResults || condition.ComparisonMethod != ComparisonMethod.Equals ||
                    string.IsNullOrWhiteSpace(condition.FilterText))
                    return null;

                switch (condition.TargetPropertyId)
                {
                    case "RegistryKeyName":
                        if (key != null || condition.FilterText.IndexOfAny(new[] { '\\', '/', '\0' }) >= 0)
                            return null;
                        key = condition.FilterText;
                        break;
                    case "DisplayName":
                    case "DisplayVersion":
                    case "Publisher":
                        break;
                    default:
                        return null;
                }
            }
            return key;
        }

        private static bool Matches(Filter filter, Registration app) =>
            filter.ComparisonEntries.Where(c => c.Enabled).All(c =>
                string.Equals(c.TargetPropertyId switch
                {
                    "RegistryKeyName" => app.Key,
                    "DisplayName" => app.Name,
                    "DisplayVersion" => app.Version,
                    "Publisher" => app.Publisher,
                    _ => null
                }, c.FilterText, StringComparison.OrdinalIgnoreCase));

        internal static Report Run(UninstallList list, bool preview, IHost host)
        {
            if (list?.Enabled != true || list.Filters == null || list.Filters.Any(f => f == null))
                return Invalid(preview, "Invalid or disabled list");

            var requests = list.Filters.Where(f => f.Enabled).Select(f => (Key: GetKey(f), Filter: f)).ToList();
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (requests.Count == 0 || requests.Any(r => r.Key == null || !keys.Add(r.Key)))
                return Invalid(preview, "Each include needs a unique, exact RegistryKeyName. See doc/strict-uninstall.md");

            var results = new List<Result>();
            bool stopped = false;
            foreach (var request in requests)
            {
                var result = stopped
                    ? new Result(request.Key, null, null, null, null, "notAttempted", null, "notRun")
                    : ProcessOne(request.Key, request.Filter, preview, host);
                results.Add(result);
                // Avoid starting another operation while a process or restart may be in progress.
                stopped |= result.Status is "timedOut" or "executionError" ||
                           (result.Installer == "msi" && result.NativeExitCode == 1641);
            }

            int code = results.All(r => r.Status == "notFound") ? 1
                : results.Any(r => r.Status is not ("removed" or "wouldRemove" or "rebootInitiated" or "rebootRequired")) ? 1603
                : results.Any(r => r.Status == "rebootInitiated") ? 1641
                : results.Any(r => r.Status == "rebootRequired") ? 3010
                : 0;
            return new Report(1, preview, code, null, results);
        }

        private static Result ProcessOne(string key, Filter filter, bool preview, IHost host)
        {
            Registration app = null;
            int? native = null;
            Result Finish(string status, string verification = "notRun") =>
                new(key, app?.Name, app?.Version, app?.View, app == null ? null : app.Msi ? "msi" : "exe",
                    status, native, verification);

            string phase = "lookupError";
            try
            {
                app = host.Lookup(key);
                if (app == null) return Finish("notFound");
                if (!Matches(filter, app)) return Finish("identityMismatch");
                if (app.Protected) return Finish("protected");
                if (!host.CanRunQuietly(app)) return Finish("noQuietCommand");
                if (preview) return Finish("wouldRemove");

                phase = "executionError";
                native = host.Execute(app);
                bool reboot = app.Msi && (native is 1641 or 3010);
                if (native != 0 && !reboot) return Finish("failed");

                phase = "verificationError";
                bool removed = host.VerifyRemoved(app);
                if (reboot)
                    return Finish(native == 1641 ? "rebootInitiated" : "rebootRequired",
                        removed ? "absent" : "pendingReboot");
                return removed ? Finish("removed", "absent") : Finish("stillInstalled", "present");
            }
            catch (TimeoutException) when (phase == "executionError")
            {
                return Finish("timedOut");
            }
            catch (Exception ex)
            {
                // Exceptions from installers can include sensitive command lines.
                Console.Error.WriteLine($"{phase}: {ex.GetType().Name}");
                return Finish(phase, phase == "verificationError" ? "unknown" : "notRun");
            }
        }
    }
}

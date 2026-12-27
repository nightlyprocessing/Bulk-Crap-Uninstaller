// SPDX-License-Identifier: Apache-2.0
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using BCU_console;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using UninstallTools.Lists;
using static BCU_console.StrictUninstall;

namespace BulkCrapUninstallerTests
{
    [TestClass]
    public class StrictUninstallTests
    {
        private sealed class FakeHost : IHost
        {
            public bool Quiet = true;
            public bool Removed = true;
            public bool Msi = true;
            public bool Protected;
            public int Lookups;
            public int Starts;
            public int Checks;
            public readonly Queue<int> Codes = new();

            public Registration Lookup(string key)
            {
                Lookups++;
                if (key == "missing") return null;
                if (key == "denied") throw new UnauthorizedAccessException();
                return new Registration(key, "Example", "1.0", "Vendor", "Registry64", Msi, Protected,
                    "secret-token");
            }

            public bool CanRunQuietly(Registration entry) => Quiet;

            public int Execute(Registration entry)
            {
                Starts++;
                if (entry.Key == "timeout") throw new TimeoutException();
                return Codes.Count == 0 ? 0 : Codes.Dequeue();
            }

            public bool VerifyRemoved(Registration entry)
            {
                Checks++;
                if (entry.Key == "unknown") throw new IOException();
                return Removed;
            }
        }

        private static Filter Target(string key) =>
            new(key, false, new FilterCondition(key, ComparisonMethod.Equals, "RegistryKeyName"));

        private static UninstallList Targets(params string[] names) =>
            new(Array.ConvertAll(names, Target));

        [TestMethod]
        public void RejectsMissingConflictingAndExtraSwitches()
        {
            foreach (var args in new[]
                     {
                         new[] { "list.bcul" }, new[] { "list.bcul", "/N", "/U" },
                         new[] { "list.bcul", "/Q" }, new[] { "list.bcul", "/U", "/J" }
                     })
            {
                Assert.AreEqual(87, RunCommand(args).ExitCode);
            }
        }

        [TestMethod]
        public void ReadsAnActualBcuListWithoutStartingAnInstaller()
        {
            var path = Path.GetTempFileName();
            try
            {
                Targets("Example-" + Guid.NewGuid().ToString("N")).SaveToFile(path);
                var report = RunCommand(new[] { path, "/N" });
                Assert.IsTrue(report.DryRun);
                Assert.AreEqual(1, report.ExitCode);
                Assert.AreEqual("notFound", report.Applications[0].Status);
                File.WriteAllText(path, "<damaged>");
                Assert.AreEqual(87, RunCommand(new[] { path, "/N" }).ExitCode);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [TestMethod]
        public void ValidatesWholeListBeforeDiscovery()
        {
            var exclude = Target("all");
            exclude.Exclude = true;
            var inverted = Target("not");
            inverted.ComparisonEntries[0].InvertResults = true;
            var host = new FakeHost();
            foreach (var list in new[]
                     {
                         Targets(), Targets("first", "FIRST"), Targets(@"folder\subkey"),
                         new UninstallList(new[] { exclude }), new UninstallList(new[] { inverted }),
                         new UninstallList(new[] { Target("good"), new Filter("broad", "all") })
                     })
            {
                Assert.AreEqual(87, Run(list, false, host).ExitCode);
            }
            Assert.AreEqual(0, host.Lookups);
        }

        [TestMethod]
        public void PreviewIsReadOnlyAndDoesNotSerializeTheCommand()
        {
            var host = new FakeHost();
            var report = Run(Targets("one"), true, host);
            Assert.AreEqual(0, report.ExitCode);
            Assert.AreEqual(0, host.Starts);
            Assert.AreEqual(0, host.Checks);
            string json = JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            using var doc = JsonDocument.Parse(json);
            Assert.IsTrue(doc.RootElement.GetProperty("dryRun").GetBoolean());
            var item = doc.RootElement.GetProperty("applications")[0];
            Assert.AreEqual("wouldRemove", item.GetProperty("status").GetString());
            Assert.AreEqual(JsonValueKind.Null, item.GetProperty("nativeExitCode").ValueKind);
            Assert.IsFalse(json.Contains("secret-token", StringComparison.Ordinal));
        }

        [TestMethod]
        public void IdentityGuardNeverBroadensTheSelection()
        {
            var host = new FakeHost();
            var list = Targets("one");
            list.Filters[0].ComparisonEntries.Add(new FilterCondition("2.0", ComparisonMethod.Equals, "DisplayVersion"));
            var report = Run(list, false, host);
            Assert.AreEqual(1603, report.ExitCode);
            Assert.AreEqual("identityMismatch", report.Applications[0].Status);
            Assert.AreEqual(0, host.Starts);
        }

        [TestMethod]
        public void MissingProtectedUnreadableAndNonQuietTargetsNeverLaunch()
        {
            var host = new FakeHost { Quiet = false };
            Assert.AreEqual(1, Run(Targets("missing"), false, host).ExitCode);
            Assert.AreEqual("lookupError", Run(Targets("denied"), false, host).Applications[0].Status);
            Assert.AreEqual("noQuietCommand", Run(Targets("one"), false, host).Applications[0].Status);
            host.Protected = true;
            Assert.AreEqual("protected", Run(Targets("two"), false, host).Applications[0].Status);
            Assert.AreEqual(0, host.Starts);
        }

        [TestMethod]
        [DataRow(true, 0, true, 0, "removed", "absent")]
        [DataRow(false, 0, false, 1603, "stillInstalled", "present")]
        [DataRow(true, 3010, false, 3010, "rebootRequired", "pendingReboot")]
        [DataRow(true, 1641, true, 1641, "rebootInitiated", "absent")]
        [DataRow(false, 3010, true, 1603, "failed", "notRun")]
        [DataRow(true, 1602, true, 1603, "failed", "notRun")]
        public void InterpretsExitCodeAndVerificationTogether(bool msi, int native, bool removed,
            int expected, string status, string verification)
        {
            var host = new FakeHost { Msi = msi, Removed = removed };
            host.Codes.Enqueue(native);
            var report = Run(Targets("one"), false, host);
            Assert.AreEqual(expected, report.ExitCode);
            Assert.AreEqual(status, report.Applications[0].Status);
            Assert.AreEqual(verification, report.Applications[0].Verification);
            Assert.AreEqual((int?)native, report.Applications[0].NativeExitCode);
            Assert.AreEqual(1, host.Starts);
        }

        [TestMethod]
        public void VerificationFailureCannotBecomeSuccess()
        {
            var report = Run(Targets("unknown"), false, new FakeHost());
            Assert.AreEqual(1603, report.ExitCode);
            Assert.AreEqual("verificationError", report.Applications[0].Status);
            Assert.AreEqual("unknown", report.Applications[0].Verification);
        }

        [TestMethod]
        public void MixedFailuresOutrankRebootAndKeepAllResults()
        {
            var host = new FakeHost();
            host.Codes.Enqueue(3010);
            host.Codes.Enqueue(5);
            var report = Run(Targets("one", "two", "three", "missing"), false, host);
            Assert.AreEqual(1603, report.ExitCode);
            Assert.AreEqual(4, report.Applications.Count);
            Assert.AreEqual("rebootRequired", report.Applications[0].Status);
            Assert.AreEqual("failed", report.Applications[1].Status);
            Assert.AreEqual("removed", report.Applications[2].Status);
            Assert.AreEqual("notFound", report.Applications[3].Status);
            Assert.AreEqual(2, host.Checks);
        }

        [TestMethod]
        [DataRow("timeout", "timedOut")]
        [DataRow("restart", "rebootInitiated")]
        public void StopsAfterTimeoutOrRestart(string key, string expected)
        {
            var host = new FakeHost();
            host.Codes.Enqueue(1641);
            var report = Run(Targets(key, "another"), false, host);
            Assert.AreEqual(1603, report.ExitCode);
            Assert.AreEqual(expected, report.Applications[0].Status);
            Assert.AreEqual("notAttempted", report.Applications[1].Status);
            Assert.AreEqual(1, host.Starts);
        }

        [TestMethod]
        public void VerificationErrorAfterRestartStillStopsTheBatch()
        {
            var host = new FakeHost();
            host.Codes.Enqueue(1641);
            var report = Run(Targets("unknown", "another"), false, host);
            Assert.AreEqual(1603, report.ExitCode);
            Assert.AreEqual("verificationError", report.Applications[0].Status);
            Assert.AreEqual("notAttempted", report.Applications[1].Status);
            Assert.AreEqual(1, host.Starts);
        }

        [TestMethod]
        public void BuildsOnlyDirectQuietCommandsWithoutExecutingThem()
        {
            const string guid = "{00000000-0000-0000-0000-000000000123}";
            var app = new FakeHost().Lookup(guid);
            var msi = WindowsUninstallHost.BuildCommand(app);
            Assert.AreEqual("msiexec.exe", Path.GetFileName(msi.FileName));
            Assert.AreEqual($"/x {guid} /qn /norestart", msi.Arguments);
            Assert.IsNull(WindowsUninstallHost.BuildCommand(app with { Key = "invalid" }));

            var exe = app with { Msi = false };
            foreach (string command in new[] { null, "cmd.exe /c example", @"\\server\app.exe",
                         @"C:\Temp\app.exe", @"C:\Program Files\Vendor\app.exe /s", "\"unclosed" })
                Assert.IsNull(WindowsUninstallHost.BuildCommand(exe with { QuietCommand = command }));

            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Example Vendor", "remove.exe");
            var start = WindowsUninstallHost.BuildCommand(exe with { QuietCommand = $"\"{path}\" /silent" });
            Assert.AreEqual(path, start.FileName);
            Assert.AreEqual("/silent", start.Arguments);
        }
    }
}

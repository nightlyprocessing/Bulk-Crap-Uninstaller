// SPDX-License-Identifier: Apache-2.0
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;
using Registration = BCU_console.StrictUninstall.Registration;

namespace BCU_console
{
    internal sealed class WindowsUninstallHost : StrictUninstall.IHost
    {
        private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        private static readonly RegistryView[] Views = Environment.Is64BitOperatingSystem
            ? new[] { RegistryView.Registry64, RegistryView.Registry32 }
            : new[] { RegistryView.Registry32 };

        // Query only the exact machine registration. The general inventory scanner can
        // skip unreadable keys, infer quiet switches and include the current user's apps.
        public Registration Lookup(string key)
        {
            Registration found = null;
            foreach (var view in Views)
            {
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var root = machine.OpenSubKey(UninstallPath) ?? throw new IOException("Missing uninstall root");
                if (!root.GetSubKeyNames().Contains(key, StringComparer.OrdinalIgnoreCase))
                    continue;
                if (found != null)
                    throw new InvalidDataException("Ambiguous uninstall registration");

                using var sub = root.OpenSubKey(key) ?? throw new IOException("Registration unavailable");
                bool Flag(string name) => Convert.ToInt32(sub.GetValue(name, 0)) != 0;
                found = new Registration(key, sub.GetValue("DisplayName") as string,
                    sub.GetValue("DisplayVersion") as string, sub.GetValue("Publisher") as string,
                    view.ToString(), Flag("WindowsInstaller"),
                    Flag("NoRemove") || Flag("SystemComponent") || sub.GetValue("ParentKeyName") != null,
                    sub.GetValue("QuietUninstallString", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string);
            }
            return found;
        }

        public bool CanRunQuietly(Registration entry)
        {
            var start = BuildCommand(entry);
            return start != null && File.Exists(start.FileName) && (!entry.Msi || ProductRegistered(entry.Key));
        }

        internal static ProcessStartInfo BuildCommand(Registration entry)
        {
            if (entry.Protected || string.IsNullOrWhiteSpace(entry.Name)) return null;
            if (entry.Msi)
            {
                // BundleProviderKey can refer to a bootstrapper. Only accept a real product key.
                if (!Guid.TryParseExact(entry.Key, "B", out var product) || product == Guid.Empty)
                    return null;
                return new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                    $"/x {product:B} /qn /norestart");
            }

            // Never parse UninstallString or retry an interactive command. Reject ambiguous
            // unquoted paths, scripts, environment expansion and shell-based invocation.
            var command = entry.QuietCommand?.Trim();
            if (string.IsNullOrEmpty(command) || command.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
                return null;
            bool quoted = command[0] == '"';
            int end = quoted ? command.IndexOf('"', 1) : command.IndexOfAny(new[] { ' ', '\t' });
            if (end < 0 && quoted) return null;
            if (end < 0) end = command.Length;
            string file = quoted ? command[1..end] : command[..end];
            int next = quoted ? end + 1 : end;
            if (next < command.Length && !char.IsWhiteSpace(command[next])) return null;
            if (!Path.IsPathFullyQualified(file) || !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFullPath(file), file, StringComparison.OrdinalIgnoreCase))
                return null;

            var folders = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 };
            if (!folders.Select(folder => Environment.GetFolderPath(folder)).Any(root =>
                    !string.IsNullOrEmpty(root) && file.StartsWith(root + @"\", StringComparison.OrdinalIgnoreCase)))
                return null;
            return new ProcessStartInfo(file, command[next..].TrimStart());
        }

        public int Execute(Registration entry)
        {
            if (Lookup(entry.Key) != entry) throw new IOException("Registration changed during preflight");
            var start = BuildCommand(entry) ?? throw new InvalidOperationException("No quiet command");
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardInput = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.WorkingDirectory = Path.GetDirectoryName(start.FileName);
            using var process = Process.Start(start) ?? throw new IOException("Process unavailable");
            process.StandardInput.Close();
            // Keep vendor output out of JSON and avoid blocking on full pipe buffers.
            using var stdout = process.StandardOutput;
            using var stderr = process.StandardError;
            _ = stdout.BaseStream.CopyToAsync(Stream.Null);
            _ = stderr.BaseStream.CopyToAsync(Stream.Null);
            if (!process.WaitForExit(30 * 60 * 1000))
                throw new TimeoutException(); // A busy installer must not be killed or retried.
            return process.ExitCode;
        }

        public bool VerifyRemoved(Registration entry)
        {
            for (int attempt = 0; ; attempt++)
            {
                if (Lookup(entry.Key) == null && (!entry.Msi || !ProductRegistered(entry.Key)))
                    return true;
                if (attempt == 10) return false;
                Thread.Sleep(1000);
            }
        }

        private static bool ProductRegistered(string key)
        {
            const uint machine = 4; // MSIINSTALLCONTEXT_MACHINE
            var code = MsiGetProductInfoExW(key.ToUpperInvariant(), null, machine, "ProductName",
                IntPtr.Zero, IntPtr.Zero);
            return code switch
            {
                0 => true,
                1605 => false, // ERROR_UNKNOWN_PRODUCT
                _ => throw new Win32Exception((int)code)
            };
        }

        [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint MsiGetProductInfoExW(string product, string userSid, uint context,
            string property, IntPtr value, IntPtr length);
    }
}

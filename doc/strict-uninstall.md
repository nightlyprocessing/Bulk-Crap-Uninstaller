# Strict unattended removal

`BCU-console uninstall-strict` is an opt-in command for machine-wide Windows registrations. Existing `uninstall`, `list`, `export` and GUI behavior is unchanged. Use a build from this branch. The stock v6.3 binary does not include this command.

## Preview first

Save this inert example as `targets.bcul`. Replace the placeholder with the **leaf name** of a known test application's uninstall key under `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall`. Both registry views are checked on 64-bit Windows. Review the actual registered publisher, name and version when adding constraints.

```xml
<UninstallList>
  <Filters>
    <Filter>
      <ComparisonEntries>
        <FilterCondition>
          <ComparisonMethod>Equals</ComparisonMethod>
          <FilterText>EXAMPLE-REPLACE-WITH-REGISTRY-KEY-NAME</FilterText>
          <TargetPropertyId>RegistryKeyName</TargetPropertyId>
        </FilterCondition>
      </ComparisonEntries>
    </Filter>
  </Filters>
</UninstallList>
```

```powershell
$report = & .\BCU-console.exe uninstall-strict .\targets.bcul /N
$code = $LASTEXITCODE
$report | ConvertFrom-Json | Select-Object -ExpandProperty applications
```

- Choose exactly one mode after the filename. `/N` or `--dry-run` checks eligibility without starting an uninstaller. `/U` performs the removal without prompting. No other switches are accepted.
- Each enabled include must have one unique `RegistryKeyName` equality. Additional exact `DisplayName`, `Publisher` and `DisplayVersion` constraints are ANDed against raw registration values, ignoring case. Missing values cannot satisfy a constraint.
- Enabled exclusions, negations, fuzzy conditions, duplicate keys and empty lists are rejected before discovery. Check the preview under the same account and architecture as the deployment.
- The list is validated as a whole. Execution is sequential and **not transactional**. An ineligible application can fail while another is removed. There is no retry, rollback, UI automation or leftover deletion.

## Execution and verification

The command requires a named HKLM registration. It refuses ambiguous registrations, protected entries, system components and entries with a parent key. It does not target per-user applications or infer commands from files.

- **MSI** requires a Windows Installer registration, a braced product GUID and a matching machine product. BCU invokes the system copy of msiexec with `/x`, `/qn` and `/norestart`.
- **EXE** requires an explicit vendor `QuietUninstallString` pointing directly to an existing executable under Program Files visible to the current process. Quote paths containing spaces. BCU does not expand environment variables, use a shell, or fall back to the normal uninstall string. This trusts the registered command and vendor's silent behavior. Test packages in a disposable VM before approving them for SYSTEM deployment. A vendor can still display UI, spawn child processes or request a restart.
- BCU checks the registration again before launch. It stops scheduling after a launch error, a 30-minute wait timeout or an MSI-initiated restart. A timed-out process may still be running. Investigate before retrying.
- After a successful exit BCU checks both registry views for up to ten seconds. For MSI it also checks Windows Installer machine product registration. Verification covers these registrations only. A bootstrapper may finish before its child process. Keep independent endpoint detection rules and recheck pending removals after reboot.

## Result contract

Standard output contains one UTF-8 JSON document. Diagnostics go to standard error. Child output and command arguments are excluded. Keep the process exit code when wrapping the executable. Treat missing or malformed JSON as an incomplete run.

```json
{
  "schemaVersion": 1,
  "dryRun": true,
  "exitCode": 1,
  "error": null,
  "applications": [
    {
      "registryKeyName": "EXAMPLE-REPLACE-WITH-REGISTRY-KEY-NAME",
      "displayName": null,
      "displayVersion": null,
      "registryView": null,
      "installer": null,
      "status": "notFound",
      "nativeExitCode": null,
      "verification": "notRun"
    }
  ]
}
```

| Exit | Meaning |
| --- | --- |
| 0 | Every target was verified absent after removal, or all targets were eligible in preview. |
| 1 | No requested keys were found. |
| 87 | Invalid arguments or list. See the top-level error. |
| 1603 | At least one target failed, was blocked, was missing from a mixed batch or was not attempted. This takes priority over reboot codes. |
| 1641 | MSI initiated a restart. This takes priority over 3010. |
| 3010 | MSI requires a restart. |

For each target, check `status`, `nativeExitCode` and `verification` together. A native code of zero with `stillInstalled` fails the batch. MSI restart results can have `pendingReboot` or `absent`. An unreadable verification produces `verificationError` and `unknown`. A missing native code means no process exit was observed.

## Windows validation

From a Visual Studio 2022 Developer PowerShell with the project's desktop workloads and .NET 8 installed, run the focused tests. They use simulated process outcomes, plus a preview against a randomly named missing key. They do not execute any uninstaller.

```powershell
msbuild source\BulkCrapUninstallerTests\BulkCrapUninstallerTests.csproj /restore /t:Build /p:Configuration=Release
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
dotnet test source\BulkCrapUninstallerTests\BulkCrapUninstallerTests.csproj -c Release --no-build --filter FullyQualifiedName~StrictUninstallTests
```

Before a rollout, validate one disposable MSI and one vendor EXE in a snapshot VM. Compare the preview, actual exit code, JSON and independent detection after removal. Repeat under the intended deployment account. Confirm a missing quiet command never starts an interactive fallback.

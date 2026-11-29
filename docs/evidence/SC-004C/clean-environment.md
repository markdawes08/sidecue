# Run the storage checks on clean Windows

SC-004C needs a clean Windows 11 x64 PC or disposable VM without development tools. Use an ordinary user account with a fresh profile and no Sidecue data. The kit uses synthetic data, runs offline and includes its runtime.

## Prepare the kit on the development PC

Use the ZIP and SHA-256 from the [SC-004F evidence](../SC-004F/2026-11-29.md), or build a fresh kit from the desired revision with the reviewed SC-004A DLL. From the checkout, run `.\tools\build-storage-verification-kit.ps1 | Format-List` in PowerShell. Keep the printed ZIP path and full SHA-256 together in the build record. Provide the tester with the ZIP and the expected SHA-256 through a trusted channel.

## Run on the clean PC

1. Save the ZIP in Downloads. Open Windows PowerShell as the ordinary user. Compare the ZIP hash with the expected digest before unblocking or extracting it. Enter these commands together so a mismatch stops the run.

   ```powershell
   $zip = Join-Path $HOME 'Downloads\sidecue-storage-verification-win-x64.zip'
   $expected = Read-Host 'Enter the SHA-256 from the trusted build record'
   if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $expected.Trim()) {
       throw 'ZIP digest mismatch. Obtain the correct archive before continuing.'
   }
   ```

2. Extract into a fresh directory under the user's local profile. Check that other unprivileged accounts cannot modify the kit or replace it through a writable parent directory. Review the ACLs in place and record the relevant rights without account names or identifiers. If these directories are shared or writable by another ordinary account, use a protected location before running the probes.

   ```powershell
   $kit = Join-Path $env:LOCALAPPDATA ('SidecueVerification\kit-' + [guid]::NewGuid().ToString('N'))
   Unblock-File -LiteralPath $zip
   Expand-Archive -LiteralPath $zip -DestinationPath $kit
   icacls $kit
   icacls (Join-Path $kit 'native')
   ```

3. Run the script. It prints each probe's exit code and the path to `report.json` in a fresh directory under `%LocalAppData%\SidecueVerification\Runs`. A nonzero exit code requires investigation. The durability probe terminates its own test processes at specific transaction boundaries.

   ```powershell
   powershell -NoProfile -ExecutionPolicy RemoteSigned -File (Join-Path $kit 'run-storage-verification.ps1')
   $LASTEXITCODE
   ```

4. Record the Windows build, account privilege, clean-machine conditions, archive hash, ACL observations, command, exit code and results in the [evidence template](../../../templates/TEST_EVIDENCE.md). Review the report for private paths and account details before sharing it. Leave generated databases and protected keys on the test machine.

Verify the loaded native identity against the [SC-004A manifest](../SC-004A/candidate-manifest.json). Record wrong/missing-key rejection, same-profile restart, encrypted artifact scans, FTS and each reported interruption boundary. DPAPI recovery here covers the same Windows user profile. SC-006A/B retain the eventual installer, installed-directory protection and startup ownership checks.

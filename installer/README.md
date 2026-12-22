# OPOP Public MSI test plan

Build on x64 Windows using the SDK selected by global.json and the .NET Framework compiler. Run .\installer\Build-TestPackage.ps1 from the public source tree. WiX 6 packages restore through NuGet. The build moves old staging directories aside and uses only public publish outputs. Allow time for cabinet compression.

The per-user installer owns %LOCALAPPDATA%\OPOP Public, its Start menu folder and optional desktop links. Its UpgradeCode is specific to this public line. Keep it stable. Bump one of the first three version fields for upgrades. Use Repair for the exact installed package. An older MSI from the shared Developer/Public line is not migrated or removed automatically.

## Before public binary distribution

- Use a disposable Windows VM and a non-production profile. The app can share %APPDATA%\OPOP, startup entries and named pipes with other editions. Keep test media separate.
- Install the editor alone, confirm its optional shortcut selection and run the Dependency Manager. Add Server and Client via Change. Confirm Start shortcuts and Desktop preferences. Check repair by restoring a missing packaged file.
- Create a test playlist, save settings and record hashes of media and configuration. Close the applications. Install a higher numbered public build. Check the selections, settings and playlist. Check downgrade rejection. Uninstall and verify user files still exist.
- Verify NDI input and output, FFmpeg fallback, audio levels and live transitions. Retest the known NDI regression. Run dotnet run --project tests/UpdateChecks -c Release -- --live. Verify a real newer stable release is announced during a future test window. This test does not publish a release.
- Resolve third-party notices, matching source requirements and licensing for the exact runtime payload. Review branding evidence, sign the final MSI and repeat tests. Do not automatically publish test builds.


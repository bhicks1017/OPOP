# OPOP 1.7.1 test build
## Open Play Out Project

OPOP is Windows broadcast automation software for scheduling programs, placing commercial breaks and switching between recorded media and live inputs. Forge integration is in progress.

This repository contains a public source snapshot. The station configuration, media, vendor installers, private release tooling and prebuilt runtime files are excluded.

Donations are optional: [Support OPOP via PayPal](https://www.paypal.com/ncp/payment/AGK3RUAWCJH2U).

## Build on 64-bit Windows

Open PowerShell in this directory. Run the dependency check first. With no switches it reports prerequisites without installing anything.

~~~powershell
.\Setup-Dependencies.ps1
~~~

Use only the switches you need. WinGet handles package selection and prompts. Reopen PowerShell after installing tools so the new PATH is available.

~~~powershell
.\Setup-Dependencies.ps1 -InstallSdk
.\Setup-Dependencies.ps1 -InstallFFmpeg
~~~

* For development, use the [x64 .NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) version 8.0.301 or a later 8.0 feature band. Visual Studio with .NET desktop development is optional.
* Install [FFmpeg](https://ffmpeg.org/download.html) with libx264 and AAC on PATH for conversions, editing and fallback playback.
* For NDI input or output, obtain the x64 runtime separately through [NDI](https://ndi.video/tools/?download=windows). A detected DLL alone does not verify live operation.
* NuGet restores project dependencies including OpenCV and LibVLC. Review [third-party notices](THIRD-PARTY-NOTICES.md) before distributing binaries.

~~~powershell
.\Setup-Dependencies.ps1 -Restore
dotnet build OPOP.sln -c Release --no-restore
~~~

Open OPOP.sln to work on the seven main projects. The VB launcher and IPC utility are separate experiments outside this build.

## First run

Use a test workstation. Start OPOP.Server, connect OPOP.Client to the same pipe, then load a short test playlist. Use Playlist Editor to set IN and OUT points and save playlists. Check both sound and picture at the destination before scheduling unattended playback.

## Testing

~~~powershell
dotnet run -c Release --project tests/OPOP.Ndi.Regression
~~~

Known issue in this snapshot: the NDI test reports an overlapping-channel failure. The fixture uses lowercase FLTp and the receiver explicitly checks uppercase FLTP. Unknown formats enter a fallback path. Verify the actual format and channel layout before relying on this test for release decisions.

## License

The existing [MIT license](LICENSE) applies to OPOP source. Third-party software has separate terms.
## Graphical dependency manager

On x64 Windows with .NET Framework 4.8, run OPOP.Dependencies.exe beside the applications or select the OPOP folder. The manager also looks under %LOCALAPPDATA%\OPOP when started outside a source or application folder. Build the standalone tool from the repository root with:

~~~powershell
.\DependencyManager\Build.ps1
~~~

The manager runs separately from OPOP and does not need the .NET 8 SDK. It checks for the Desktop Runtime used by Playlist Editor, FFmpeg, the NDI runtime and Server libraries. Select Details to see the detected path. WinGet installations of the Desktop Runtime and FFmpeg require confirmation. Download links are provided for manual setup. LibVLC and OpenCV come with the Server build. Embedded OpenCV is reported as unverified. File checks alone cannot verify codecs, live signals or working capture. Use Setup-Dependencies.ps1 to check FFmpeg encoders and restore developer packages.

Choose Check again after setup. If PATH changed, restart the manager. Select Server, Client or PlaylistEditor and confirm the executable path before launching. Use only trusted installation folders.


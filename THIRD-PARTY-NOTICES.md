# Third-Party Notices

OPOP includes or references third-party software. Each component remains subject to its own license. This notice is an inventory aid and does not replace the complete license texts or corresponding-source obligations required for a particular binary release.

## .NET 8

OPOP self-contained applications include Microsoft .NET runtime components. See the .NET distribution and license information at <https://github.com/dotnet/core> and <https://dotnet.microsoft.com/platform/free>.

## LibVLCSharp and LibVLC

- LibVLCSharp 3.9.4
- LibVLCSharp.WPF 3.9.4
- VideoLAN.LibVLC.Windows 3.0.21
- Declared package license: LGPL-2.1-or-later
- Source: <https://code.videolan.org/videolan/LibVLCSharp> and <https://code.videolan.org/videolan/vlc>

Release packaging must retain applicable LGPL notices and satisfy relinking/source requirements for the exact LibVLC binaries and plugins distributed.

## OpenCvSharp and OpenCV

- OpenCvSharp4 4.8.0.20230708
- OpenCvSharp4.WpfExtensions 4.8.0.20230708
- OpenCvSharp4.runtime.win 4.8.0.20230708
- Declared package license: Apache-2.0
- Source: <https://github.com/shimat/opencvsharp> and <https://github.com/opencv/opencv>

The Windows runtime includes `OpenCvSharpExtern.dll` and `opencv_videoio_ffmpeg480_64.dll` (file/product version `2023.06.0`). Verification of the binary identified the embedded FFmpeg lineage as 4.4.4. The final release package therefore requires the exact OpenCV runtime notices and FFmpeg 4.4.4 corresponding source/build information for this NuGet binary; unrelated FFmpeg n5.1.4/ffmpeg.wasm materials are not matching source.

## FFmpeg Developer payload

The Developer MSI can include a standalone FFmpeg shared build and its DLLs. The checked-in distribution contains a GPLv3 license file and identifies the build as GPL. FFmpeg source and licensing information is available at <https://ffmpeg.org/>.

Do not publicly distribute that Developer payload until the exact build configuration, notices, and complete corresponding source are archived and offered as required by its license. The repository's generic FFmpeg source directory is not automatically proof that it exactly corresponds to the distributed binary.

## NDI runtime

OPOP can load `Processing.NDI.Lib.x64.dll`. NDI is third-party proprietary software. Redistribution requires authorization from the rights holder and compliance with its terms. The repository currently treats `legal/ndi/NDI-Redistribution-License.pdf` as mandatory evidence for any public package that bundles this runtime.

## WiX Toolset

The MSI is built with WiX Toolset SDK 6.0.0 and WixToolset.UI.wixext 6.0.0. Source and license information: <https://github.com/wixtoolset/wix>.

## Required release attachments

Before publishing a binary release, include:

- this notice file;
- the OPOP MIT license;
- complete license texts required by the components actually present;
- corresponding-source materials or offers required for the exact LGPL/GPL binaries; and
- proprietary redistribution notices and evidence where applicable.

## Current unresolved retained-binary materials

- VideoLAN.LibVLC.Windows 3.0.21: complete license/notices, matching source, and applicable relinking materials for the exact Windows runtime and retained plugins, including x264-related GPL components identified by binary verification.
- OpenCvSharp4.runtime.win 4.8.0.20230708: package notices plus matching OpenCV/FFmpeg 4.4.4 source and build configuration for `opencv_videoio_ffmpeg480_64.dll`.

These are publication blockers until the materials are placed in the release source package and cross-referenced by hash/version.

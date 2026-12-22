[CmdletBinding(SupportsShouldProcess)]
param([switch]$InstallSdk,[switch]$InstallFFmpeg,[switch]$Restore)
$ErrorActionPreference = 'Stop'
function Request-Package([string]$Id) {
    if (!(Get-Command winget.exe -ErrorAction SilentlyContinue)) {throw 'WinGet unavailable. See manual download links in README.md.'}
    & winget.exe install --id $Id --exact --source winget
    if ($LASTEXITCODE) {throw "WinGet failed for $Id. See README.md."}
    Write-Host 'Open a fresh terminal and rerun the check after installation.'
}
Push-Location $PSScriptRoot
try {
    $sdk = $null
    if (Get-Command dotnet.exe -ErrorAction SilentlyContinue) {
        $sdk = & dotnet.exe --version
        if ($LASTEXITCODE -ne 0) {$sdk=$null}
    }
    if ($sdk) {Write-Host "Build SDK ready ($sdk)"}
    else {
        Write-Host 'Missing compatible .NET 8 SDK. Use -InstallSdk.'
        if ($InstallSdk -and $PSCmdlet.ShouldProcess('Microsoft.DotNet.SDK.8','Install via WinGet')) {
            Request-Package 'Microsoft.DotNet.SDK.8'
        }
    }
    $ff = @((Get-Command ffmpeg.exe -ErrorAction SilentlyContinue).Source, "$env:ProgramFiles\ffmpeg\bin\ffmpeg.exe", 'C:\ffmpeg\bin\ffmpeg.exe','C:\ffmpeg\ffmpeg.exe', "$env:LOCALAPPDATA\Microsoft\WinGet\Links\ffmpeg.exe") | Where-Object {$_ -and (Test-Path -LiteralPath $_ -PathType Leaf)} | Select-Object -First 1
    if ($ff) {
        Write-Host "FFmpeg found at $ff"
        $list = & $ff -hide_banner -encoders | Out-String
        if ($LASTEXITCODE -or $list -notmatch '\slibx264\s' -or $list -notmatch '\saac\s') {Write-Warning 'Could not verify libx264 and AAC encoders.'}
    } else {
        Write-Host 'FFmpeg missing for editing and fallback playback. Use -InstallFFmpeg.'
        if ($InstallFFmpeg -and $PSCmdlet.ShouldProcess('Gyan.FFmpeg','Install via WinGet')) {
            Request-Package 'Gyan.FFmpeg'
        }
    }
    $ndi = @($env:NDI_RUNTIME_DIR,"$env:ProgramFiles\NDI","$env:ProgramFiles\NewTek","$env:ProgramFiles\NDI Tools") | Where-Object {$_ -and (Test-Path -LiteralPath $_)} | ForEach-Object {Get-ChildItem -LiteralPath $_ -Recurse -File -Filter Processing.NDI.Lib.x64.dll -ErrorAction SilentlyContinue} | Select-Object -First 1
    if ($ndi) {Write-Host "NDI DLL found at $($ndi.FullName). Verify on a test feed."}
    else {Write-Host 'Optional NDI runtime missing in standard locations. See https://ndi.video/tools/?download=windows'}
    if ($Restore -and $PSCmdlet.ShouldProcess('OPOP.sln','Restore NuGet packages')) {
        if (!$sdk) {throw 'Reopen PowerShell after installing the SDK and run -Restore again.'}
        & dotnet.exe restore OPOP.sln -p:Configuration=Release
        if ($LASTEXITCODE) {throw 'NuGet restore failed.'}
    }
} finally {Pop-Location}


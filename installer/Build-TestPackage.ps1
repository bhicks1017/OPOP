# Local test package only. Do not publish without review of runtime licenses and matching sources.
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    & .\DependencyManager\Build.ps1
    foreach ($name in 'Server','Client','PlaylistEditor') {
        $target = "artifacts\msi\$name"
        if (Test-Path $target) {
            $previous = Join-Path 'artifacts' ("previous-" + $name + '-' + [guid]::NewGuid().ToString('N'))
            Move-Item -LiteralPath $target -Destination $previous
        }
        dotnet publish "playout.$name\Playout.$name.csproj" -c Release -r win-x64 -p:PublicRelease=true -o $target
        if ($LASTEXITCODE) {throw "$name publish failed"}
    }
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo((Resolve-Path 'artifacts\msi\Server\OPOP.Server.exe')).FileVersion
    $version = ([version]$version).ToString(3)
    foreach ($name in 'Client','PlaylistEditor') {
        $other = [Diagnostics.FileVersionInfo]::GetVersionInfo((Resolve-Path "artifacts\msi\$name\OPOP.$name.exe")).FileVersion
        if (([version]$other).ToString(3) -ne $version) {throw 'Application versions do not match'}
    }
    dotnet build installer\OPOP.Installer.wixproj -c Release -p:Platform=x64 "-p:PublicVersion=$version"
    if ($LASTEXITCODE) {throw 'WiX build failed'}
    & .\installer\Verify.ps1 -Path "installer\bin\x64\Release\OPOP-Public-$version-x64.msi"
} finally {Pop-Location}

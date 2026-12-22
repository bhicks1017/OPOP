param([Parameter(Mandatory)][string]$Path)
$ErrorActionPreference='Stop'
$engine=New-Object -ComObject WindowsInstaller.Installer
$db=$engine.OpenDatabase((Resolve-Path -LiteralPath $Path).Path,0)
function Read-MsiColumn([string]$table,[string]$column) {
    $query='SELECT '+$column+' FROM '+$table
    $view=$db.OpenView($query)
    [void]$view.Execute()
    while($row=$view.Fetch()){$row.StringData(1)}
    [void]$view.Close()
}
$files=Read-MsiColumn File FileName | ForEach-Object {($_ -split '\|')[-1]}
$forbidden=$files -match '^(Processing\.NDI.*|ffmpeg\.exe|ffprobe\.exe|lib(avcodec|swscale|x26410b)_plugin\.dll|MidsouthHold\.jpg|.*\.(lib|pdb|mp4|mxf|mpg|mkv))$'
if($forbidden){throw "Unexpected payload: $forbidden"}
foreach($file in 'OPOP.Client.exe','OPOP.Server.exe','OPOP.PlaylistEditor.exe','OPOP.Dependencies.exe','libvlc.dll','libvlccore.dll','LICENSE.txt','THIRD-PARTY-NOTICES.md'){
 if($files -notcontains $file){throw "Missing $file"}
}
$features=Read-MsiColumn Feature Feature
foreach($name in 'Base','Server','Client','PlaylistEditor','ServerDesktop','ClientDesktop','PlaylistEditorDesktop'){
 if($features -notcontains $name){throw "Missing $name"}
}
if(@(Read-MsiColumn Shortcut Shortcut).Count -ne 7){throw 'Invalid shortcut count'}
if((Read-MsiColumn Upgrade UpgradeCode) -contains '{48EACA59-FEA7-4EEF-9652-ECE0130250EA}'){throw 'Legacy installer conflict'}
if((Read-MsiColumn Upgrade UpgradeCode) -notcontains '{E2DD104A-44A8-426C-8F2F-9CB023027AB4}'){throw 'No public upgrade rule'}
if((Read-MsiColumn InstallExecuteSequence Action) -notcontains 'MigrateFeatureStates'){throw 'Missing migration action'}
if((Read-MsiColumn RemoveFile FileName) -match '.'){throw 'Unexpected explicit file removal'}
if((Read-MsiColumn ControlEvent Argument) -notcontains 'OpenManager'){throw 'Launch option missing'}
Write-Host "Verified $($files.Count) files, seven features, seven shortcuts, public upgrade rules and Finish action."


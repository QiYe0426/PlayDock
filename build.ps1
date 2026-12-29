param(
 [switch]$Test,
 [string]$GameDir = (Join-Path $PSScriptRoot '..\EmojiRumble\发行版\本地试玩')
)
$ErrorActionPreference='Stop'
# Resolve the caller's path before changing the working directory. GameDir may
# be the extracted Windows release itself or its enclosing directory.
$source=(Get-Item -LiteralPath $GameDir).FullName
$gameExe='疯狂 emoji 乱斗.exe'
if(-not (Test-Path -LiteralPath (Join-Path $source $gameExe) -PathType Leaf)){
 $folders=@(Get-ChildItem -LiteralPath $source -Directory | Where-Object {
  Test-Path -LiteralPath (Join-Path $_.FullName $gameExe) -PathType Leaf
 })
 if($folders.Count -ne 1){throw '请用 -GameDir 指定 EmojiRumble-Windows.zip 解压后包含游戏 EXE 的文件夹。'}
 $source=$folders[0].FullName
}
$gameFiles=@($gameExe,'怎么玩.txt','Godot-LICENSE.txt','Noto-Sans-SC-LICENSE.txt')
if(Test-Path -LiteralPath (Join-Path $source '角色数据.html') -PathType Leaf){$gameFiles+='角色数据.html'}
foreach($file in $gameFiles){
 if(-not (Test-Path -LiteralPath (Join-Path $source $file) -PathType Leaf)){throw "游戏发行包中缺少 $file"}
}
Set-Location -LiteralPath $PSScriptRoot
$fx=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$build=Join-Path $PSScriptRoot 'dist\PlayDock'
$bundle=Join-Path $build 'Games\EmojiRumble'
New-Item -ItemType Directory -Path $bundle -Force |Out-Null
$app=Join-Path $build 'PlayDock.exe'
$refs=@('System.dll','System.Core.dll','System.Net.Http.dll','System.IO.Compression.dll','System.Web.Extensions.dll','System.Xaml.dll','System.Xml.dll','WPF\PresentationCore.dll','WPF\PresentationFramework.dll','WPF\WindowsBase.dll')
$flags=@('/nologo','/langversion:5','/codepage:65001','/optimize+','/platform:x64')
foreach ($ref in $refs) {$flags+='/r:'+(Join-Path $fx $ref)}
$tools=Join-Path $PSScriptRoot 'qa\tools'
New-Item -ItemType Directory -Path $tools -Force |Out-Null
& "$fx\csc.exe" @flags /target:exe "/out:$tools\IconMaker.exe" IconMaker.cs
if($LASTEXITCODE -ne 0){throw 'icon build failed'}
& "$tools\IconMaker.exe" "$tools\play.ico"
if($LASTEXITCODE -ne 0){throw 'icon render failed'}
& "$fx\csc.exe" @flags /target:winexe "/win32icon:$tools\play.ico" "/out:$app" /resource:Shell.xaml,Shell.xaml /resource:Rumble.xaml,Rumble.xaml Library.cs Shell.cs
if($LASTEXITCODE -ne 0){throw 'UI build failed'}
foreach($file in $gameFiles) {
 Copy-Item -LiteralPath (Join-Path $source $file) -Destination $bundle
}
Copy-Item -LiteralPath '说明.txt' -Destination $build
if($Test){
 $probe=Join-Path $PSScriptRoot ('qa\'+[guid]::NewGuid().ToString('N'))
 New-Item -ItemType Directory -Path $probe -Force |Out-Null
 & "$fx\csc.exe" @flags /target:exe "/out:$probe\LibraryTests.exe" Library.cs LibraryTests.cs
 if($LASTEXITCODE -ne 0){throw 'test build'}
 & "$probe\LibraryTests.exe"
 if($LASTEXITCODE -ne 0){throw 'LibraryTests'}
 $testApp=Join-Path $probe 'ShellTests.exe'
 & "$fx\csc.exe" @flags /target:winexe /define:QA "/out:$testApp" /resource:Shell.xaml,Shell.xaml /resource:Rumble.xaml,Rumble.xaml Library.cs Shell.cs ShellTests.cs
 if($LASTEXITCODE -ne 0){throw 'UI tests build'}
 $fixture=Join-Path $probe 'Games\EmojiRumble'
 New-Item -ItemType Directory -Path $fixture -Force |Out-Null
 New-Item -ItemType File -Path (Join-Path $fixture '疯狂 emoji 乱斗.exe') -Force |Out-Null
 $p=Start-Process -FilePath $testApp -WindowStyle Hidden -ArgumentList ('"'+$probe+'"') -PassThru -Wait
 if($p.ExitCode -ne 0){Get-Content -LiteralPath "$probe\error.txt";throw 'render check failed'}
 Write-Output "UI test   $probe"
}
Write-Output "Built   $app"
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.IO.Compression
$archive=Join-Path $PSScriptRoot 'dist\PlayDock-Windows-x64.zip'
$stage=Join-Path $tools ([guid]::NewGuid().ToString('N')+'.zip')
$payload=@('PlayDock.exe','说明.txt')
foreach($file in $gameFiles){$payload+="Games/EmojiRumble/$file"}
$zip=[IO.Compression.ZipFile]::Open($stage,[IO.Compression.ZipArchiveMode]::Create,[Text.Encoding]::UTF8)
try {
 foreach($file in $payload){
  [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,(Join-Path $build $file),"PlayDock/$file",[IO.Compression.CompressionLevel]::Optimal) |Out-Null
 }
} finally {$zip.Dispose()}
$reader=[IO.Compression.ZipFile]::OpenRead($stage)
try {
 if ($reader.Entries.Count -ne $payload.Count) {throw 'Unexpected release contents'}
 foreach ($entry in $reader.Entries) {
   $stream=$entry.Open()
   try {
     $origin=Join-Path "$PSScriptRoot\dist" $entry.FullName
     if ((Get-FileHash -InputStream $stream).Hash -ne (Get-FileHash -LiteralPath $origin).Hash) {throw $entry.FullName}
     Write-Output "Verified   $($entry.FullName)"
   } finally {$stream.Dispose()}
 }
} finally {$reader.Dispose()}
Copy-Item -LiteralPath $stage -Destination $archive -Force
Remove-Item -LiteralPath $stage
Get-Item -LiteralPath $archive|Format-List FullName,Length

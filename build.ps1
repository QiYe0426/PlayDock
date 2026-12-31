param(
 [switch]$Test,
 [string]$OutputDir = (Join-Path $PSScriptRoot 'dist'),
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
$pck='疯狂 emoji 乱斗.pck'
if(Test-Path -LiteralPath (Join-Path $source $pck) -PathType Leaf){
 $gameFiles+=$pck
}else{
 $stream=[IO.File]::OpenRead((Join-Path $source $gameExe))
 try{
  $stream.Seek(-4,[IO.SeekOrigin]::End) | Out-Null
  $footer=New-Object byte[] 4
  if($stream.Read($footer,0,4) -ne 4 -or [Text.Encoding]::ASCII.GetString($footer) -ne 'GDPC'){
   throw "游戏缺少同名 .pck，且 EXE 中未找到嵌入包。"
  }
 }finally{$stream.Dispose()}
}
if(Test-Path -LiteralPath (Join-Path $source '角色数据.html') -PathType Leaf){$gameFiles+='角色数据.html'}
foreach($file in $gameFiles){
 if(-not (Test-Path -LiteralPath (Join-Path $source $file) -PathType Leaf)){throw "游戏发行包中缺少 $file"}
}
Set-Location -LiteralPath $PSScriptRoot
$fx=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$OutputDir=[IO.Path]::GetFullPath($OutputDir)
$build=Join-Path $OutputDir 'PlayDock'
$bundle=Join-Path $build 'Games\EmojiRumble'
New-Item -ItemType Directory -Path $bundle -Force |Out-Null
$app=Join-Path $build 'PlayDock.exe'
if($gameFiles -notcontains $pck -and (Test-Path -LiteralPath (Join-Path $bundle $pck))){
 throw "输出目录中有其他版本的 .pck，请使用干净的输出目录。"
}
$refs=@('System.dll','System.Security.dll','System.Core.dll','System.Net.Http.dll','System.IO.Compression.dll','System.Web.Extensions.dll','System.Xaml.dll','System.Xml.dll','WPF\PresentationCore.dll','WPF\PresentationFramework.dll','WPF\WindowsBase.dll')
$refs+='System.Drawing.dll','System.Windows.Forms.dll'
$flags=@('/nologo','/langversion:5','/codepage:65001','/optimize+','/platform:x64')
foreach ($ref in $refs) {$flags+='/r:'+(Join-Path $fx $ref)}
$tools=Join-Path $PSScriptRoot 'qa\tools'
New-Item -ItemType Directory -Path $tools -Force |Out-Null
& "$fx\csc.exe" @flags /target:exe "/out:$tools\IconMaker.exe" IconMaker.cs
if($LASTEXITCODE -ne 0){throw 'icon build failed'}
& "$tools\IconMaker.exe" "$tools\play.ico"
if($LASTEXITCODE -ne 0){throw 'icon render failed'}
$ui=@('/resource:Shell.xaml,Shell.xaml','/resource:RumbleCover.png,RumbleCover.png','/resource:auth\client-id.txt,PlayDock.ClientId','/resource:Art\Hit.png,Hit.png','/resource:Art\First.png,First.png','/resource:Art\Shadow.png,Shadow.png','Featured.cs','Gallery.cs','Glass.cs','BrandMotion.cs','CardTransition.cs','Shelf.cs','Artwork.cs','Library.cs','Locations.cs','Search.cs','Identity.cs','Shell.cs','Discovery.cs','Settings.cs','UpdateCheck.cs','Play.cs','SingleInstance.cs','LauncherUpdate.cs','LauncherInstaller.cs','LauncherPrompt.cs')
& "$fx\csc.exe" @flags /target:winexe "/win32icon:$tools\play.ico" "/out:$app" @ui
if($LASTEXITCODE -ne 0){throw 'UI build failed'}
foreach($file in $gameFiles) {
 Copy-Item -LiteralPath (Join-Path $source $file) -Destination $bundle
}
Copy-Item -LiteralPath '说明.txt' -Destination $build
if($Test){
 $probe=Join-Path $PSScriptRoot ('qa\'+[guid]::NewGuid().ToString('N'))
 New-Item -ItemType Directory -Path $probe -Force |Out-Null
 $suites=[ordered]@{
  LibraryTests=@('Library.cs','Locations.cs')
  LocationTests=@('Library.cs','Locations.cs')
  FeaturedTests=@('Library.cs','Locations.cs','Search.cs','Featured.cs')
  SearchTests=@('Library.cs','Locations.cs','Search.cs')
  UpdateCheckTests=@('Library.cs','Locations.cs','Search.cs','UpdateCheck.cs')
  IdentityTests=@('Identity.cs','/resource:auth\client-id.txt,PlayDock.ClientId')
  ArtworkTests=@('Artwork.cs')
  LauncherUpdateTests=@('LauncherUpdate.cs')
  LauncherInstallerTests=@('LauncherInstaller.cs')
 }
 foreach($suite in $suites.Keys){
  $sources=$suites[$suite]+@("$suite.cs")
  & "$fx\csc.exe" @flags /target:exe "/out:$probe\$suite.exe" @sources
  if($LASTEXITCODE -ne 0){throw "test build failed $suite"}
  if($suite -eq 'IdentityTests'){& "$probe\$suite.exe" --embedded}else{& "$probe\$suite.exe"}
  if($LASTEXITCODE -ne 0){throw "$suite failed"}
 }
 $testApp=Join-Path $probe 'ShellTests.exe'
 & "$fx\csc.exe" @flags /target:winexe /define:QA "/out:$testApp" @ui ShellTests.cs
 if($LASTEXITCODE -ne 0){throw 'UI tests build'}
 $fixture=Join-Path $probe 'Games\EmojiRumble'
 New-Item -ItemType Directory -Path $fixture -Force |Out-Null
 New-Item -ItemType File -Path (Join-Path $fixture '疯狂 emoji 乱斗.exe') -Force |Out-Null
 $p=Start-Process -FilePath $testApp -WindowStyle Hidden -ArgumentList ('"'+$probe+'"') -PassThru -Wait
 if($p.ExitCode -ne 0){Get-Content -LiteralPath "$probe\error.txt";throw 'render check failed'}
 Write-Output "UI test   $probe"
 $oneTest=Join-Path $probe 'InstanceTests.exe'
 & "$fx\csc.exe" @flags /target:winexe "/out:$oneTest" SingleInstance.cs SingleInstanceTests.cs
 if($LASTEXITCODE -ne 0){throw 'instance test build failed'}
 $p=Start-Process -FilePath $oneTest -WindowStyle Hidden -PassThru -Wait
 if($p.ExitCode -ne 0){Get-Content -LiteralPath "$probe\instance-error.txt";throw 'instance tests failed'}
 Write-Output 'Single instance tests passed'
}
Write-Output "Built   $app"
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.IO.Compression
$archive=Join-Path $OutputDir 'PlayDock-Windows-x64.zip'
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
     $origin=Join-Path $OutputDir $entry.FullName
     if ((Get-FileHash -InputStream $stream).Hash -ne (Get-FileHash -LiteralPath $origin).Hash) {throw $entry.FullName}
     Write-Output "Verified   $($entry.FullName)"
   } finally {$stream.Dispose()}
 }
} finally {$reader.Dispose()}
Copy-Item -LiteralPath $stage -Destination $archive -Force
Remove-Item -LiteralPath $stage
Get-Item -LiteralPath $archive|Format-List FullName,Length

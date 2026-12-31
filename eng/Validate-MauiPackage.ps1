[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$ExpectedVersion
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$directory = (Resolve-Path -LiteralPath $PackageDirectory).Path
$packagePath = Join-Path $directory "TripleG3.P2P.Maui.$ExpectedVersion.nupkg"
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($packagePath)
try {
    $entries = @($archive.Entries | Where-Object FullName -Like '*.nuspec')
    if ($entries.Count -ne 1) { throw 'Expected exactly one MAUI package nuspec.' }
    $reader = [IO.StreamReader]::new($entries[0].Open())
    try { [xml]$manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
    $metadata = $manifest.SelectSingleNode("/*[local-name()='package']/*[local-name()='metadata']")
    if ($metadata.id -ne 'TripleG3.P2P.Maui' -or $metadata.version -ne $ExpectedVersion -or $metadata.license.'#text' -ne 'GPL-3.0-only') {
        throw 'MAUI package identity, version or license is invalid.'
    }
    $names = @($archive.Entries | ForEach-Object FullName)
    if ('README.md' -notin $names -or 'lib/net11.0/TripleG3.P2P.Maui.dll' -notin $names) { throw 'Missing neutral MAUI assembly or README.' }
    $android = @($names | Where-Object { $_ -match '^lib/net11\.0-android[^/]+/TripleG3\.P2P\.Maui\.dll$' })
    if ($android.Count -ne 1) { throw 'Expected one Android MAUI assembly.' }
    $windows = @($names | Where-Object { $_ -match '^lib/net11\.0-windows[^/]+/TripleG3\.P2P\.Maui\.dll$' })
    if ($windows.Count -ne 1) { throw 'Expected one Windows MAUI assembly.' }
    $groups = @($metadata.SelectNodes("*[local-name()='dependencies']/*[local-name()='group']"))
    if ($groups.Count -ne 3) { throw 'Expected neutral, Android and Windows dependency groups.' }
    foreach ($framework in @('net11.0', ($android[0] -split '/')[1], ($windows[0] -split '/')[1])) {
        $group = @($groups | Where-Object { $_.GetAttribute('targetFramework') -eq $framework })
        if ($group.Count -ne 1) { throw "Missing dependency group for $framework." }
        $core = @($group[0].SelectNodes("*[local-name()='dependency']") | Where-Object { $_.id -eq 'TripleG3.P2P' })
        if ($core.Count -ne 1 -or $core[0].version -notin @($ExpectedVersion, "[$ExpectedVersion, )")) {
            throw "Core dependency version does not match $ExpectedVersion for $framework."
        }
    }
} finally { $archive.Dispose() }

$temp = Join-Path ([IO.Path]::GetTempPath()) "P2P-MauiConsumer-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $temp | Out-Null
try {
    $source = [Security.SecurityElement]::Escape($directory)
    [IO.File]::WriteAllText((Join-Path $temp 'NuGet.Config'), "<configuration><packageSources><clear/><add key=`"local`" value=`"$source`"/><add key=`"nuget.org`" value=`"https://api.nuget.org/v3/index.json`"/></packageSources><packageSourceMapping><clear/><packageSource key=`"local`"><package pattern=`"TripleG3.P2P`"/><package pattern=`"TripleG3.P2P.Maui`"/></packageSource><packageSource key=`"nuget.org`"><package pattern=`"Microsoft.*`"/><package pattern=`"System.*`"/><package pattern=`"Xamarin.*`"/><package pattern=`"GoogleGson`"/></packageSource></packageSourceMapping></configuration>")
    [IO.File]::WriteAllText((Join-Path $temp 'Consumer.csproj'), "<Project Sdk=`"Microsoft.NET.Sdk`"><PropertyGroup><TargetFrameworks>net11.0;net11.0-android;net11.0-windows10.0.19041.0</TargetFrameworks><UseMaui>true</UseMaui><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup><ItemGroup><PackageReference Include=`"TripleG3.P2P.Maui`" Version=`"$ExpectedVersion`"/><PackageReference Include=`"Microsoft.Maui.Controls`" Version=`"11.0.0`"/></ItemGroup></Project>")
    [IO.File]::WriteAllText((Join-Path $temp 'Consumer.cs'), @'
using TripleG3.P2P.Maui;
#if ANDROID
using TripleG3.P2P.Maui.Platforms.Android;
#endif
#if WINDOWS
using TripleG3.P2P.Maui.Platforms.Windows;
#endif
public static class P2PMauiPackageProbe
{
    public static P2PSessionSupervisor Create() => new(_ => Task.FromResult(P2PSessionResult.Complete));
    public static P2PSessionSupervisor CreateWithOptions() => new(_ => Task.FromResult(P2PSessionResult.Complete), new P2PSupervisorOptions { StopTimeout = TimeSpan.FromSeconds(5) });
    public static P2PMultiPeerSupervisor<string> CreatePeers() => new(2, 4);
    public static IP2PNetworkChangeHints CreateHints() => new MauiNetworkChangeHints();
    public static Type OwnedStream => typeof(TripleG3.P2P.Transfer.OwnedDuplexStream);
#if ANDROID
    public static Type AndroidOwner => typeof(AndroidP2PSession);
#endif
#if WINDOWS
    public static Type WindowsOwner => typeof(WindowsP2PSession);
#endif
}
'@)
    $originalPackages = $env:NUGET_PACKAGES
    try {
        $env:NUGET_PACKAGES = Join-Path ([IO.Path]::GetTempPath()) "P2P-MauiPackages-$([Guid]::NewGuid().ToString('N'))"
        & dotnet restore (Join-Path $temp 'Consumer.csproj') --configfile (Join-Path $temp 'NuGet.Config')
        if ($LASTEXITCODE -ne 0) { throw 'MAUI consumer restore failed.' }
        & dotnet build (Join-Path $temp 'Consumer.csproj') -c Release --no-restore --warnaserror
        if ($LASTEXITCODE -ne 0) { throw 'MAUI consumer build failed.' }
    } finally {
        Remove-Item -LiteralPath $env:NUGET_PACKAGES -Recurse -Force -ErrorAction SilentlyContinue
        $env:NUGET_PACKAGES = $originalPackages
    }
    Write-Host "Validated MAUI package $ExpectedVersion and neutral/Android/Windows consumers."
} finally { Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue }

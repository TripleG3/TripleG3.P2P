[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$ExpectedVersion
)
$ErrorActionPreference = 'Stop'
$directory = (Resolve-Path -LiteralPath $PackageDirectory).Path
$packagePath = Join-Path $directory "TripleG3.P2P.SqlServer.$ExpectedVersion.nupkg"
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($packagePath)
try {
    $names = @($archive.Entries | ForEach-Object FullName)
    foreach ($required in @('lib/net11.0/TripleG3.P2P.SqlServer.dll', 'contentFiles/any/any/LeaseSchema.sql', 'contentFiles/any/any/DeliverySchema.sql', 'contentFiles/any/any/RecipientSchema.sql', 'USAGE.md')) {
        if ($required -notin $names) { throw "Missing package entry: $required" }
    }
    $entries = @($archive.Entries | Where-Object FullName -Like '*.nuspec')
    if ($entries.Count -ne 1) { throw 'Expected exactly one nuspec.' }
    $reader = [IO.StreamReader]::new($entries[0].Open())
    try { [xml]$manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
    $metadata = $manifest.SelectSingleNode("/*[local-name()='package']/*[local-name()='metadata']")
    if ($metadata.id -ne 'TripleG3.P2P.SqlServer' -or $metadata.version -ne $ExpectedVersion -or $metadata.license.'#text' -ne 'GPL-3.0-only') {
        throw 'Provider package identity, version or license is invalid.'
    }
    $dependencies = @($metadata.SelectNodes("*[local-name()='dependencies']/*[local-name()='group']/*[local-name()='dependency']"))
    $core = @($dependencies | Where-Object { $_.id -eq 'TripleG3.P2P' })
    if ($core.Count -ne 1 -or $core[0].version -notin @($ExpectedVersion, "[$ExpectedVersion, )")) {
        throw 'Provider core dependency version does not match the release.'
    }
    if (@($dependencies | Where-Object { $_.id -eq 'Microsoft.Data.SqlClient' }).Count -ne 1) { throw 'Missing SQL client dependency.' }
} finally { $archive.Dispose() }
$temp = Join-Path ([IO.Path]::GetTempPath()) "P2P-SqlConsumer-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $temp | Out-Null
try {
    $source = [Security.SecurityElement]::Escape($directory)
    [IO.File]::WriteAllText((Join-Path $temp 'NuGet.Config'), "<configuration><packageSources><clear/><add key=`"local`" value=`"$source`"/><add key=`"nuget.org`" value=`"https://api.nuget.org/v3/index.json`"/></packageSources><packageSourceMapping><clear/><packageSource key=`"local`"><package pattern=`"TripleG3.P2P`"/><package pattern=`"TripleG3.P2P.SqlServer`"/></packageSource><packageSource key=`"nuget.org`"><package pattern=`"Microsoft.*`"/><package pattern=`"System.*`"/><package pattern=`"Azure.*`"/><package pattern=`"Newtonsoft.Json`"/><package pattern=`"runtime.*`"/></packageSource></packageSourceMapping></configuration>")
    [IO.File]::WriteAllText((Join-Path $temp 'Consumer.csproj'), "<Project Sdk=`"Microsoft.NET.Sdk`"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup><ItemGroup><PackageReference Include=`"TripleG3.P2P.SqlServer`" Version=`"$ExpectedVersion`" /></ItemGroup></Project>")
    [IO.File]::WriteAllText((Join-Path $temp 'Program.cs'), 'using TripleG3.P2P.SqlServer; using TripleG3.P2P.Hubs; IConnectedDeviceHostAuthority authority = new SqlServerHostAuthority("Server=localhost;Database=sample;Integrated Security=true;Connect Timeout=5", TimeSpan.FromSeconds(30)); Console.WriteLine(authority.GetType().Name);')
    $originalPackages = $env:NUGET_PACKAGES
    try {
        $env:NUGET_PACKAGES = Join-Path $temp 'packages'
        & dotnet restore (Join-Path $temp 'Consumer.csproj') --configfile (Join-Path $temp 'NuGet.Config')
        if ($LASTEXITCODE -ne 0) { throw 'Provider consumer restore failed.' }
        & dotnet build (Join-Path $temp 'Consumer.csproj') -c Release --no-restore --warnaserror
        if ($LASTEXITCODE -ne 0) { throw 'Provider consumer build failed.' }
    } finally { $env:NUGET_PACKAGES = $originalPackages }
    Write-Host "Validated SQL provider $ExpectedVersion and clean consumer."
} finally { Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue }

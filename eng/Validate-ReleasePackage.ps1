[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string]$PackageDirectory,

    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string]$ExpectedVersion
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Invoke-Dotnet {
    param(
        [Parameter(Mandatory)]
        [string[]]$Arguments
    )

    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
    }
}

$resolvedPackageDirectory = (Resolve-Path -LiteralPath $PackageDirectory).Path
$packages = @(
    Get-ChildItem -LiteralPath $resolvedPackageDirectory -File -Filter '*.nupkg' |
        Where-Object Name -eq "TripleG3.P2P.$ExpectedVersion.nupkg"
)
$symbolPackages = @(
    Get-ChildItem -LiteralPath $resolvedPackageDirectory -File -Filter '*.snupkg' |
        Where-Object Name -eq "TripleG3.P2P.$ExpectedVersion.snupkg"
)

if ($packages.Count -ne 1) {
    throw "Expected exactly one TripleG3.P2P package for version $ExpectedVersion in $resolvedPackageDirectory."
}

if ($symbolPackages.Count -ne 1) {
    throw "Expected exactly one TripleG3.P2P symbols package for version $ExpectedVersion in $resolvedPackageDirectory."
}

$temporaryDirectory = Join-Path ([System.IO.Path]::GetTempPath()) "TripleG3.P2P-package-validation-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $temporaryDirectory | Out-Null

try {
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    $package = $packages[0]
    $symbolPackage = $symbolPackages[0]
    $assemblyPath = Join-Path $temporaryDirectory 'TripleG3.P2P.dll'
    $archive = [System.IO.Compression.ZipFile]::OpenRead($package.FullName)
    $mainPackageEntries = @{}

    try {
        foreach ($entry in $archive.Entries) {
            $mainPackageEntries[$entry.FullName] = $true
        }

        $nuspecEntries = @($archive.Entries | Where-Object FullName -Like '*.nuspec')
        if ($nuspecEntries.Count -ne 1) {
            throw 'Package must contain exactly one nuspec file.'
        }

        $nuspecReader = [System.IO.StreamReader]::new($nuspecEntries[0].Open())
        try {
            [xml]$manifest = $nuspecReader.ReadToEnd()
        }
        finally {
            $nuspecReader.Dispose()
        }

        $metadata = $manifest.SelectSingleNode("/*[local-name()='package']/*[local-name()='metadata']")
        if ($null -eq $metadata) {
            throw 'Package nuspec does not contain metadata.'
        }

        $packageId = $metadata.SelectSingleNode("*[local-name()='id']").InnerText
        $packageVersion = $metadata.SelectSingleNode("*[local-name()='version']").InnerText
        $licenseExpression = $metadata.SelectSingleNode("*[local-name()='license']").InnerText

        if ($packageId -ne 'TripleG3.P2P') {
            throw "Unexpected package id '$packageId'."
        }

        if ($packageVersion -ne $ExpectedVersion) {
            throw "Package version '$packageVersion' does not match '$ExpectedVersion'."
        }

        if ($licenseExpression -ne 'GPL-3.0-only') {
            throw "Unexpected package license '$licenseExpression'."
        }

        $dependencyGroups = @($metadata.SelectNodes("*[local-name()='dependencies']/*[local-name()='group']"))
        $unexpectedFrameworkGroups = @($dependencyGroups | Where-Object {
            $targetFramework = $_.GetAttribute('targetFramework')
            -not [string]::IsNullOrWhiteSpace($targetFramework) -and $targetFramework -ne 'net11.0'
        })
        if ($unexpectedFrameworkGroups.Count -ne 0) {
            $frameworks = $unexpectedFrameworkGroups | ForEach-Object { $_.GetAttribute('targetFramework') }
            throw "Package contains unexpected dependency framework groups: $($frameworks -join ', ')."
        }

        $legacyFrameworkEntries = @($archive.Entries | Where-Object { $_.FullName -like 'lib/net9.0/*' -or $_.FullName -like 'lib/net10.0/*' })
        if ($legacyFrameworkEntries.Count -ne 0) {
            throw 'Package must not contain legacy net9.0 or net10.0 assets.'
        }

        foreach ($requiredEntry in @('README.md', 'LICENSE', 'lib/net11.0/TripleG3.P2P.dll')) {
            if ($null -eq $archive.GetEntry($requiredEntry)) {
                throw "Package is missing $requiredEntry."
            }
        }

        $assemblyEntry = $archive.GetEntry('lib/net11.0/TripleG3.P2P.dll')
        $assemblyInput = $assemblyEntry.Open()
        try {
            $assemblyOutput = [System.IO.File]::Create($assemblyPath)
            try {
                $assemblyInput.CopyTo($assemblyOutput)
            }
            finally {
                $assemblyOutput.Dispose()
            }
        }
        finally {
            $assemblyInput.Dispose()
        }
    }
    finally {
        $archive.Dispose()
    }

    $symbolArchive = [System.IO.Compression.ZipFile]::OpenRead($symbolPackage.FullName)
    try {
        $symbolPdbEntries = @($symbolArchive.Entries | Where-Object FullName -Like 'lib/*.pdb')
        if ($symbolPdbEntries.Count -eq 0) {
            throw 'Symbols package does not contain any PDB files under lib/.'
        }

        foreach ($pdbEntry in $symbolPdbEntries) {
            $matchingDll = [System.IO.Path]::ChangeExtension($pdbEntry.FullName, '.dll')
            if (-not $mainPackageEntries.ContainsKey($matchingDll)) {
                throw "Symbols package entry '$($pdbEntry.FullName)' has no matching '$matchingDll' in the main package."
            }
        }
    }
    finally {
        $symbolArchive.Dispose()
    }

    $consumerDirectory = Join-Path $temporaryDirectory 'consumer'
    New-Item -ItemType Directory -Path $consumerDirectory | Out-Null

    $packageSource = [System.Security.SecurityElement]::Escape($resolvedPackageDirectory)
    $consumerNuGetConfig = Join-Path $consumerDirectory 'NuGet.Config'
    [System.IO.File]::WriteAllText($consumerNuGetConfig, @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$packageSource" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
  </packageSources>
  <packageSourceMapping>
    <clear />
    <packageSource key="local"><package pattern="TripleG3.P2P" /></packageSource>
    <packageSource key="nuget.org"><package pattern="Microsoft.*" /><package pattern="System.*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@)

    $consumerProject = Join-Path $consumerDirectory 'PackageConsumer.csproj'
    [System.IO.File]::WriteAllText($consumerProject, @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="TripleG3.P2P" Version="$ExpectedVersion" />
  </ItemGroup>
</Project>
"@)

    $consumerProgram = Join-Path $consumerDirectory 'Program.cs'
    [System.IO.File]::WriteAllText($consumerProgram, @"
using System.Net;
using System.Reflection;
using TripleG3.P2P.Attributes;
using TripleG3.P2P.Core;
using TripleG3.P2P.Hubs;

var version = typeof(ProtocolConfiguration).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
if (version != "$ExpectedVersion") throw new InvalidOperationException("The package assembly informational version is invalid.");
var configuration = new ProtocolConfiguration
{
    LocalPort = 9000,
    OutboundEndPoints = [new IPEndPoint(IPAddress.Loopback, 9001)],
    SerializationProtocol = SerializationProtocol.LengthPrefixed
};

ISerialBus bus = SerialBusFactory.CreateUdp();
bus.SubscribeTo<PackageConsumerMessage>(_ => { });
IHubCatalog catalog = new HubCatalog();
var hub = catalog.CreateChatHub(Guid.NewGuid());
var memberId = Guid.NewGuid();
hub.Join(memberId, "PackageConsumer");
var dispatch = hub.SendMessage(memberId, "ready");
var customDispatch = hub.RouteMessage(memberId, new PackageConsumerEvent(true));
var notifications = catalog.CreateNotificationsHub(Guid.NewGuid());
var device = notifications.RegisterDevice(Guid.NewGuid(), memberId, NotificationPlatform.Android, "en-US");
var notificationDispatch = notifications.Route(
    new NotificationRequest("Ready", "Open the app."),
    NotificationRecipient.ForDevices(device.DeviceId));
var wireDelivery = notificationDispatch.Deliveries[0].ToWireDelivery();
var videoChat = catalog.CreateVideoChatHub(Guid.NewGuid());
videoChat.Join(memberId, "PackageConsumer");
videoChat.SetCameraEnabled(memberId, true);
var mediaRoute = videoChat.GetMediaRoute(memberId, VideoChatMediaKind.Video);
var mediaClock = new RtpMediaClock(0, TimeSpan.TicksPerSecond);
var mediaTimestamps = mediaClock.Map(TimeSpan.TicksPerSecond);
Console.WriteLine($"{configuration.SerializationProtocol}:{bus.IsListening}:{dispatch.Revision}:{customDispatch.Revision}:{wireDelivery.Platform}:{mediaRoute.RoutingRevision}:{mediaTimestamps.VideoTimestamp90k}");

[P2PMessage("PackageConsumerMessage")]
public sealed record PackageConsumerMessage([property: P2PProperty(1)] string Text);

[P2PMessage("PackageConsumerEvent")]
public sealed record PackageConsumerEvent([property: P2PProperty(1)] bool Enabled);
"@)

    $originalPackages = $env:NUGET_PACKAGES
    try {
        $env:NUGET_PACKAGES = Join-Path $temporaryDirectory 'packages'
        Invoke-Dotnet -Arguments @('restore', $consumerProject, '--configfile', $consumerNuGetConfig)
        Invoke-Dotnet -Arguments @('build', $consumerProject, '--configuration', 'Release', '--no-restore', '--warnaserror')
        Invoke-Dotnet -Arguments @('run', '--project', $consumerProject, '--configuration', 'Release', '--no-build', '--no-restore')
    }
    finally { $env:NUGET_PACKAGES = $originalPackages }

    Write-Host "Validated package $($package.Name) and a clean package consumer."
}
finally {
    Remove-Item -LiteralPath $temporaryDirectory -Recurse -Force -ErrorAction SilentlyContinue
}
<#
.SYNOPSIS
Builds the Goo that Loom for Mac ships, from the fork's pinned tag, and prints the path of its Goo.dll.

.DESCRIPTION
Loom for Mac runs on a Goo built from antopilo/goo, a fork of obselate/goo at the release Loom references (Core/Lokn.Core.csproj) with the
macOS rendering fixes: partial redraws kept in a persistent color target, and frames started as soon as the GPU frees their slot. Windows
builds keep the NuGet package. Set LoknGooPath to the printed path while building or publishing for macOS, and LocalGoo.targets swaps that
Goo.dll in for the package's. The release and CI workflows do this in their macOS jobs. The build needs the .NET SDK the fork's global.json
names; the G# compiler restores from NuGet.

.EXAMPLE
$env:LoknGooPath = pwsh scripts/goo-mac.ps1; pwsh scripts/publish.ps1
#>
param(
	# The fork's tag or commit to build. Raise it, in this one place, to ship newer Goo changes.
	[string] $Ref = 'loom-mac-4',

	# Where the fork is cloned and built.
	[string] $Folder = ( Join-Path ( [IO.Path]::GetTempPath() ) "loom-goo-$Ref" )
)

. "$PSScriptRoot/common.ps1"

if ( -not ( Test-Path ( Join-Path $Folder '.git' ) ) )
{
	git -c advice.detachedHead=false clone --quiet --depth 1 --branch $Ref https://github.com/antopilo/goo $Folder | Out-Host
	if ( $LASTEXITCODE -ne 0 )
	{
		throw "Could not clone antopilo/goo at $Ref."
	}
}

# Goo's own global.json picks its SDK, so it builds from its folder.
Push-Location $Folder
try
{
	dotnet build Goo/Goo.gsproj -c Release -p:TreatWarningsAsErrors=true -nologo -v q | Out-Host
	if ( $LASTEXITCODE -ne 0 )
	{
		throw "Goo $Ref did not build."
	}
}
finally
{
	Pop-Location
}

Join-Path $Folder 'Goo/bin/Release/net10.0/Goo.dll'

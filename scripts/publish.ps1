<#
.SYNOPSIS
Publishes Loom as a self-contained folder that runs on a PC without .NET, or as Loom.app on a Mac.

.DESCRIPTION
Publishes Loom for win-x64 with the .NET runtime included, and every built-in
module in the modules folder beside Loom.exe. The output is a folder, not one
file: the source-module compiler reads the framework assemblies from disk, and
the modules are found by reflection, so single-file and trimming would break them.

On macOS it publishes for osx-arm64 into the app bundle Loom.app in the output
folder: the same files, with Goo's MoltenVK and SDL libraries, go to
Contents/MacOS beside the Loom executable, the icon (assets/brand/loom.icns) to
Contents/Resources, and assets/macos/Info.plist with the version to Contents.
The bundle is signed with the hardened runtime and assets/macos/Loom.entitlements:
ad hoc, which runs on this Mac, or with the Developer ID certificate that
$env:LOOM_MAC_SIGN_IDENTITY names, such as 'Developer ID Application: Name (TEAMID)'.

The folder is cleared first, so it holds only this build. Exits non-zero when
the publish or the signing fails or a module is missing from the output.

.EXAMPLE
pwsh scripts/publish.ps1
pwsh scripts/publish.ps1 -Output D:\Builds\Loom
#>
param(
	# The folder to publish into. Defaults to artifacts\publish\win-x64 in the repository; on macOS, the folder Loom.app goes into,
	# artifacts/publish/osx-arm64.
	[string] $Output,
	# The release version, such as 0.2.0. Defaults to the Version in Lokn.csproj.
	[string] $Version
)

. "$PSScriptRoot/common.ps1"

$runtime = Get-LoknRuntime
if ( -not $Output )
{
	$Output = "$RepoRoot/artifacts/publish/$runtime"
}

$Output = [IO.Path]::GetFullPath( $Output )
if ( Test-Path $Output )
{
	Remove-Item $Output -Recurse -Force
}

# A Mac app's files live in its bundle, beside the executable in Contents/MacOS, where Goo finds MoltenVK and SDL.
$app = if ( $IsMacOS ) { Join-Path $Output 'Loom.app' }
$files = if ( $IsMacOS ) { Join-Path $app 'Contents/MacOS' } else { $Output }

# Global properties flow to the module projects, so their deploy step copies each DLL into the published modules folder.
$modules = Join-Path $files ( 'modules' + [IO.Path]::DirectorySeparatorChar )
Write-Host "Publishing Loom to $Output..."
dotnet publish "$RepoRoot/Lokn.csproj" -c Release -r $runtime --self-contained -nologo -v q `
	-o $files `
	-p:PublishSingleFile=false `
	-p:PublishTrimmed=false `
	-p:SatelliteResourceLanguages=en `
	"-p:LoknModulesDirectory=$modules" `
	$( if ( $Version ) { "-p:Version=$Version" } )
if ( $LASTEXITCODE -ne 0 )
{
	Write-Host 'PUBLISH FAILED'
	exit $LASTEXITCODE
}

# The shipped modules are the ones Lokn.csproj builds; test-only modules such as Welcome are not among them.
$expected = ( [xml]( Get-Content "$RepoRoot/Lokn.csproj" -Raw ) ).Project.ItemGroup.ProjectReference |
	Where-Object { $_.ReferenceOutputAssembly -eq 'false' } |
	ForEach-Object { "$( [IO.Path]::GetFileNameWithoutExtension( $_.Include.Replace( '\', '/' ) ) ).dll" }
$missing = @( $expected | Where-Object { -not ( Test-Path ( Join-Path $modules $_ ) ) } )
if ( $missing.Count -gt 0 )
{
	Write-Host "PUBLISH FAILED: modules missing from the output: $( $missing -join ', ' )"
	exit 1
}

if ( $IsMacOS )
{
	if ( -not $Version )
	{
		$Version = Get-LoknVersion
	}

	$contents = Join-Path $app 'Contents'
	$resources = Join-Path $contents 'Resources'
	New-Item -ItemType Directory $resources -Force | Out-Null
	( Get-Content "$RepoRoot/assets/macos/Info.plist" -Raw ).Replace( "`r`n", "`n" ).Replace( '{Version}', $Version ) |
		Set-Content ( Join-Path $contents 'Info.plist' ) -NoNewline
	Set-Content ( Join-Path $contents 'PkgInfo' ) 'APPL????' -NoNewline
	Copy-Item "$RepoRoot/assets/brand/loom.icns" ( Join-Path $resources 'loom.icns' )

	$identity = Get-MacSigningIdentity
	Write-Host "Signing Loom.app ($( if ( $identity -eq '-' ) { 'ad hoc' } else { $identity } ))..."
	$signing = @( '--force', '--deep', '--sign', $identity, '--options', 'runtime', '--entitlements', "$RepoRoot/assets/macos/Loom.entitlements" )
	if ( $identity -ne '-' )
	{
		# Apple notarizes only code with a secure timestamp; an ad hoc signature has none.
		$signing += '--timestamp'
	}

	codesign @signing $app
	if ( $LASTEXITCODE -ne 0 )
	{
		Write-Host 'PUBLISH FAILED: codesign could not sign Loom.app'
		exit 1
	}

	codesign --verify --deep --strict $app
	if ( $LASTEXITCODE -ne 0 )
	{
		Write-Host 'PUBLISH FAILED: the signature of Loom.app does not verify'
		exit 1
	}
}

$size = ( Get-ChildItem $Output -Recurse -File | Measure-Object Length -Sum ).Sum / 1MB
Write-Host ( 'PUBLISH OK ({0} modules, {1:N0} MB): {2}' -f $expected.Count, $size, $( if ( $IsMacOS ) { $app } else { $Output } ) )

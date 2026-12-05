<#
.SYNOPSIS
Builds Loom's Windows installer, Loom-win-Setup.exe, or on a Mac its installer package, Loom-osx-Setup.pkg, and disk image, Loom-osx.dmg.

.DESCRIPTION
Publishes Loom (scripts/publish.ps1) and packs it with Velopack's vpk tool, restored from
dotnet-tools.json. The installer needs no questions and no administrator: it shows the animated
splash in assets\installer\splash.gif with a progress bar, installs to %LOCALAPPDATA%\Loom,
puts a shortcut on the desktop and starts Loom, which writes its own Start menu shortcut.
Uninstalling from Settings > Apps removes the install folder and the shortcuts, and keeps the
user's data in %LOCALAPPDATA%\Lokn.

On macOS vpk adds its updater to the published Loom.app and signs it again (see publish.ps1 for the
identity). Loom-osx-Setup.pkg installs Loom.app to /Applications and starts it; Loom-osx.dmg holds the
same app to drag to Applications, and Loom-osx-Portable.zip the same in a zip. Each of them updates
itself like the Windows install. With a Developer ID, these variables sign and notarize them, so
Gatekeeper opens them without asking:
  LOOM_MAC_SIGN_IDENTITY       'Developer ID Application: Name (TEAMID)', which signs the app and the disk image
  LOOM_MAC_INSTALLER_IDENTITY  'Developer ID Installer: Name (TEAMID)', which signs the installer package
  LOOM_MAC_NOTARY_PROFILE      a notarytool keychain profile (xcrun notarytool store-credentials), which notarizes all three
  LOOM_MAC_KEYCHAIN            the keychain holding them, when it is not the default one
Without them the app is signed ad hoc and nothing is notarized: macOS then asks the user to allow Loom
once, in System Settings > Privacy & Security.

The output folder keeps earlier releases, so vpk can build update packages (deltas) against
them. A version can be packed once; raise <Version> in Lokn.csproj, or pass -Version, for the
next one. Delete the folder to start over.

Exits non-zero when the publish or the pack fails.

.EXAMPLE
pwsh scripts/installer.ps1
pwsh scripts/installer.ps1 -Version 0.2.0
#>
param(
	# The release version, such as 0.2.0. Defaults to the Version in Lokn.csproj.
	[string] $Version,
	# The folder the installer and release packages go to. Defaults to artifacts\installer in the repository.
	[string] $Output
)

. "$PSScriptRoot/common.ps1"

if ( -not $Version )
{
	$Version = Get-LoknVersion
}

if ( -not $Output )
{
	$Output = "$RepoRoot/artifacts/installer"
}

$runtime = Get-LoknRuntime
$publish = "$RepoRoot/artifacts/publish/$runtime"
& "$PSScriptRoot/publish.ps1" -Output $publish -Version $Version
if ( $LASTEXITCODE -ne 0 )
{
	Write-Host 'INSTALLER FAILED: the publish failed'
	exit $LASTEXITCODE
}

Push-Location $RepoRoot
try
{
	dotnet tool restore | Out-Null
	if ( $LASTEXITCODE -ne 0 )
	{
		Write-Host 'INSTALLER FAILED: dotnet tool restore could not get vpk'
		exit $LASTEXITCODE
	}

	# The version's section of CHANGELOG.md becomes the release notes; a release must have one.
	$changelog = Get-Content "$RepoRoot/CHANGELOG.md" -Raw
	$section = [regex]::Match( $changelog, '(?ms)^## ' + [regex]::Escape( $Version ) + '\s*$(.+?)(?=^## |\z)' )
	if ( -not $section.Success )
	{
		Write-Host "INSTALLER FAILED: CHANGELOG.md has no '## $Version' section"
		exit 1
	}

	$notes = Join-Path ( [IO.Path]::GetTempPath() ) "Loom-$Version-notes.md"
	Set-Content $notes $section.Groups[1].Value.Trim()

	Write-Host "Packing Loom $Version..."
	if ( $IsMacOS )
	{
		# The bundle publish.ps1 made is packed as it is, with its Info.plist; vpk signs it again once its updater is inside.
		$signing = @( '--signAppIdentity', ( Get-MacSigningIdentity ), '--signEntitlements', "$RepoRoot/assets/macos/Loom.entitlements" )
		if ( $env:LOOM_MAC_INSTALLER_IDENTITY )
		{
			$signing += '--signInstallIdentity', $env:LOOM_MAC_INSTALLER_IDENTITY
		}

		if ( $env:LOOM_MAC_NOTARY_PROFILE )
		{
			$signing += '--notaryProfile', $env:LOOM_MAC_NOTARY_PROFILE
		}

		if ( $env:LOOM_MAC_KEYCHAIN )
		{
			$signing += '--keychain', $env:LOOM_MAC_KEYCHAIN
		}

		dotnet vpk pack `
			--packId Loom `
			--packTitle Loom `
			--runtime $runtime `
			--packVersion $Version `
			--packDir "$publish/Loom.app" `
			--mainExe Loom `
			--icon "$RepoRoot/assets/brand/loom.icns" `
			@signing `
			--releaseNotes $notes `
			--outputDir $Output
	}
	else
	{
		# The desktop shortcut carries Loom's app ID, so the taskbar groups it with Loom's window.
		# Loom writes the Start menu shortcut itself, with the toast activator Windows needs for notifications.
		dotnet vpk pack `
			--packId Loom `
			--packTitle Loom `
			--runtime $runtime `
			--packVersion $Version `
			--packDir $publish `
			--mainExe Loom.exe `
			--icon "$RepoRoot/assets/brand/loom.ico" `
			--splashImage "$RepoRoot/assets/installer/splash.gif" `
			--splashProgressColor '#d5a583' `
			--shortcuts Desktop `
			--aumid dev.lokn.desktop `
			--releaseNotes $notes `
			--outputDir $Output
	}
	if ( $LASTEXITCODE -ne 0 )
	{
		Write-Host 'INSTALLER FAILED: vpk pack failed'
		exit $LASTEXITCODE
	}
}
finally
{
	Pop-Location
}

$setup = Join-Path $Output $( if ( $IsMacOS ) { 'Loom-osx-Setup.pkg' } else { 'Loom-win-Setup.exe' } )
if ( -not ( Test-Path $setup ) )
{
	Write-Host "INSTALLER FAILED: vpk did not write $setup"
	exit 1
}

if ( $IsMacOS )
{
	# The disk image holds the packed app, updater included, beside a link to Applications to drag it onto.
	$image = Join-Path $Output 'Loom-osx.dmg'
	$stage = Join-Path ( [IO.Path]::GetTempPath() ) "Loom-$Version-dmg"
	if ( Test-Path $stage )
	{
		Remove-Item $stage -Recurse -Force
	}

	New-Item -ItemType Directory $stage | Out-Null
	try
	{
		ditto -x -k ( Join-Path $Output 'Loom-osx-Portable.zip' ) $stage
		New-Item -ItemType SymbolicLink -Path ( Join-Path $stage 'Applications' ) -Target '/Applications' | Out-Null
		hdiutil create -quiet -ov -volname Loom -srcfolder $stage -fs APFS -format UDZO $image
		if ( $LASTEXITCODE -ne 0 )
		{
			Write-Host 'INSTALLER FAILED: hdiutil could not create the disk image'
			exit 1
		}
	}
	finally
	{
		Remove-Item $stage -Recurse -Force
	}

	$identity = Get-MacSigningIdentity
	if ( $identity -ne '-' )
	{
		$keychain = if ( $env:LOOM_MAC_KEYCHAIN ) { @( '--keychain', $env:LOOM_MAC_KEYCHAIN ) } else { @() }
		codesign --force --sign $identity --timestamp @keychain $image
		if ( $LASTEXITCODE -ne 0 )
		{
			Write-Host 'INSTALLER FAILED: codesign could not sign the disk image'
			exit 1
		}

		if ( $env:LOOM_MAC_NOTARY_PROFILE )
		{
			xcrun notarytool submit $image --keychain-profile $env:LOOM_MAC_NOTARY_PROFILE @keychain --wait
			if ( $LASTEXITCODE -ne 0 )
			{
				Write-Host 'INSTALLER FAILED: Apple did not notarize the disk image'
				exit 1
			}

			xcrun stapler staple $image | Out-Null
		}
	}
}

Write-Host ( 'INSTALLER OK (Loom {0}, {1:N0} MB): {2}' -f $Version, ( ( Get-Item $setup ).Length / 1MB ), $setup )

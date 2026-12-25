<#
.SYNOPSIS
Builds Loom for iPhone and runs it in the iOS simulator, or with -Device on the iPhone connected to this Mac.

.DESCRIPTION
Needs Xcode and the .NET ios workload (dotnet workload install ios). The first run builds the Goo the Mac app ships (scripts/goo-mac.ps1) and the
native libraries the app embeds (scripts/ios-natives.sh: Goo's text runtime and MoltenVK, in artifacts/ios/natives); later runs reuse them. Each
run has Xcode build what changed of the Live Activity (Mobile/LiveActivity: its widget extension and the framework the app reaches ActivityKit
through, in artifacts/ios/activity), which the app embeds too.

By default the app is built for the simulator, with no Apple account, installed on a booted iPhone simulator (booting one when none runs) and
launched; its console output follows in this terminal until it exits or Ctrl+C. The simulator runs without a window unless -Show opens Xcode's
window on it (Device Hub from Xcode 27, the Simulator app before); xcrun simctl io booted screenshot <file> captures its screen either way.

-Device builds Release for the connected iPhone instead, signed for an Apple account's team in Xcode (Settings > Accounts; a free Apple ID's
Personal Team works, its builds stop opening after 7 days until run again). It first builds Mobile/Signing with -allowProvisioningUpdates, so
Xcode creates and renews the Apple Development certificate and the dev.lokn.ios and dev.lokn.ios.activity profiles (the app's and its Live
Activity's) and registers the phone, then installs and launches Loom there. The phone needs Developer Mode on. Prints IOS RUNNING, IOS BUILT or IOS FAILED.

.EXAMPLE
pwsh scripts/ios.ps1 -Show

.EXAMPLE
pwsh scripts/ios.ps1 -Device
#>
param(
	# Builds without installing or launching.
	[switch] $NoRun,

	# Opens Xcode's simulator window, to use the app by hand.
	[switch] $Show,

	# Builds the native libraries again even when they exist.
	[switch] $RebuildNatives,

	# The simulator to use, by name, such as 'iPhone 17 Pro'; defaults to the booted one, else the newest iPhone.
	[string] $Simulator,

	# Opens a Loom link once the app started, such as 'lokn://conversations/open/<chat>', as if the user had followed it.
	[string] $Open,

	# Builds for the iPhone connected to this Mac instead of the simulator, signed for the team below.
	[switch] $Device,

	# The team that signs a -Device build, such as WR85M24755; defaults to the first team of the account Xcode is signed in to.
	[string] $Team
)

. "$PSScriptRoot/common.ps1"

function Fail( [string] $Message )
{
	Write-Host $Message
	Write-Host 'IOS FAILED'
	exit 1
}

# The newest of Xcode's profiles for a bundle identifier, as the Mobile/Signing build made it, or null.
function Find-Profile( [string] $BundleId )
{
	$name = "iOS Team Provisioning Profile: $BundleId"
	$decoded = Join-Path ( [IO.Path]::GetTempPath() ) 'loom-profile.plist'
	$found = Get-ChildItem "$HOME/Library/Developer/Xcode/UserData/Provisioning Profiles", "$HOME/Library/MobileDevice/Provisioning Profiles" -File -ErrorAction Ignore |
		ForEach-Object {
			security cms -D -i $_.FullName -o $decoded 2>$null
			if ( $LASTEXITCODE -eq 0 -and ( plutil -extract Name raw $decoded ) -eq $name )
			{
				[pscustomobject]@{ Path = $_.FullName; Expires = [datetime]( plutil -extract ExpirationDate raw $decoded ) }
			}
		} | Sort-Object Expires -Descending | Select-Object -First 1
	Remove-Item $decoded -ErrorAction Ignore
	return $found.Path
}

if ( -not $IsMacOS )
{
	Fail 'Loom for iPhone builds on a Mac.'
}

xcodebuild -version *> $null
if ( $LASTEXITCODE -ne 0 )
{
	Fail 'Xcode is missing: install it from the App Store, open it once, then run sudo xcode-select -s /Applications/Xcode.app.'
}

# The Mac app's Goo, with its rendering fixes: Metal draws through MoltenVK on iPhones as on Macs. LoknGooPath, as elsewhere, names a local Goo
# build to use instead, such as ~/Dev/goo/Goo/bin/Release/net10.0/Goo.dll; its checkout also provides the text runtime's sources.
$goo = if ( $env:LoknGooPath ) { $env:LoknGooPath } else { & "$PSScriptRoot/goo-mac.ps1" | Select-Object -Last 1 }
if ( -not $goo -or -not ( Test-Path $goo ) )
{
	Fail 'The Goo for Apple platforms did not build.'
}
# <clone>/Goo/bin/Release/net10.0/Goo.dll
$gooSource = Split-Path -Parent ( Split-Path -Parent ( Split-Path -Parent ( Split-Path -Parent ( Split-Path -Parent $goo ) ) ) )

$natives = Join-Path $RepoRoot 'artifacts/ios/natives'
$required = 'MoltenVK.xcframework', 'goo-harfbuzz.xcframework', 'goo-harfbuzz-gpu.xcframework'
if ( $RebuildNatives -or ( $required | Where-Object { -not ( Test-Path ( Join-Path $natives $_ ) ) } ) )
{
	Write-Host 'Building the iOS native libraries...'
	bash "$PSScriptRoot/ios-natives.sh" $gooSource $natives
	if ( $LASTEXITCODE -ne 0 )
	{
		Fail 'The iOS native libraries did not build.'
	}
}

$project = Join-Path $RepoRoot 'Mobile/Lokn.iOS/Lokn.iOS.csproj'
$configuration = if ( $Device ) { 'Release' } else { 'Debug' }
$runtime = if ( $Device ) { 'ios-arm64' } else { 'iossimulator-arm64' }
$signing = @()
if ( $Device )
{
	$team = if ( $Team ) { $Team }
		else { ( defaults read com.apple.dt.Xcode IDEProvisioningTeamByIdentifier 2>$null | Select-String 'teamID = "?(\w+)"?;' | Select-Object -First 1 ).Matches.Groups[1].Value }
	if ( -not $team )
	{
		Fail 'Xcode has no Apple account: add one in Xcode > Settings > Accounts (a free Apple ID works), or pass -Team.'
	}

	$list = Join-Path ( [IO.Path]::GetTempPath() ) 'loom-ios-devices.json'
	xcrun devicectl list devices --json-output $list *> $null
	$phone = ( Get-Content $list -Raw | ConvertFrom-Json ).result.devices |
		Where-Object { $_.hardwareProperties.reality -eq 'physical' -and $_.hardwareProperties.platform -eq 'iOS' } | Select-Object -First 1
	if ( -not $phone )
	{
		Fail 'No iPhone is connected: plug it in, unlock it and trust this Mac.'
	}
	$udid = $phone.hardwareProperties.udid

	# Xcode creates and renews the certificate and the profile only for its own projects, so the small one in Mobile/Signing is built for them.
	Write-Host "Renewing the signing profile for $($phone.deviceProperties.name) with team $team..."
	$signingData = Join-Path ( [IO.Path]::GetTempPath() ) 'loom-ios-signing'
	xcodebuild -project ( Join-Path $RepoRoot 'Mobile/Signing/LoomSign.xcodeproj' ) -scheme LoomSign -destination "id=$udid" -derivedDataPath $signingData `
		-allowProvisioningUpdates -allowProvisioningDeviceRegistration "DEVELOPMENT_TEAM=$team" -quiet build
	if ( $LASTEXITCODE -ne 0 )
	{
		Fail 'Xcode could not make the signing certificate or profile: check the account in Xcode > Settings > Accounts.'
	}
	$signing = '-p:CodesignKey=Apple Development', '-p:CodesignProvision=iOS Team Provisioning Profile: dev.lokn.ios'
}

# The Live Activity, at the app's version, which an extension must share with its app. Xcode builds it unsigned; the .NET build embeds it and signs
# it with the app's identity. On an iPhone the extension also needs its own profile inside it and the entitlements that profile grants, from which
# the .NET build signs it.
$sdk = if ( $Device ) { 'iphoneos' } else { 'iphonesimulator' }
$manifest = Get-Content $project -Raw
$version = [regex]::Match( $manifest, '<ApplicationDisplayVersion>([^<]+)<' ).Groups[1].Value
$build = [regex]::Match( $manifest, '<ApplicationVersion>([^<]+)<' ).Groups[1].Value
$activity = Join-Path $RepoRoot 'artifacts/ios/activity'
Write-Host 'Building the Live Activity...'
xcodebuild -project ( Join-Path $RepoRoot 'Mobile/LiveActivity/LoomActivity.xcodeproj' ) -target LoomActivity -target LoomLiveActivity -configuration Release `
	-sdk $sdk ARCHS=arm64 "SYMROOT=$activity" "OBJROOT=$activity/obj" CODE_SIGNING_ALLOWED=NO "MARKETING_VERSION=$version" "CURRENT_PROJECT_VERSION=$build" -quiet build
if ( $LASTEXITCODE -ne 0 )
{
	Fail 'The Live Activity did not build.'
}
$appex = Join-Path $activity "Release-$sdk/LoomActivity.appex"
$entitlements = Join-Path $activity "Release-$sdk/LoomActivity.entitlements"
Remove-Item $entitlements -ErrorAction Ignore
if ( $Device )
{
	$activityProfile = Find-Profile 'dev.lokn.ios.activity'
	if ( -not $activityProfile )
	{
		Fail 'Xcode made no profile for the Live Activity (dev.lokn.ios.activity): build Mobile/Signing in Xcode once to see why.'
	}
	Copy-Item $activityProfile ( Join-Path $appex 'embedded.mobileprovision' )
	# The profile grants the extension's identifier, the team and debugging; its keychain wildcard is left out, as Xcode leaves it out.
	$decoded = Join-Path ( [IO.Path]::GetTempPath() ) 'loom-activity-profile.plist'
	security cms -D -i $activityProfile -o $decoded
	plutil -extract Entitlements xml1 -o $entitlements $decoded
	plutil -remove keychain-access-groups $entitlements *> $null
	Remove-Item $decoded
}

# An incremental build keeps the Goo.dll and precompiled code of the Goo it last bundled, so a different or rebuilt Goo starts the app's build clean.
$gooStamp = Join-Path $RepoRoot 'Mobile/Lokn.iOS/obj/goo.txt'
$gooIdentity = "$goo $(( Get-FileHash $goo ).Hash)"
if ( -not ( Test-Path $gooStamp ) -or ( Get-Content $gooStamp -Raw ).Trim() -ne $gooIdentity )
{
	Remove-Item -Recurse -Force ( Join-Path $RepoRoot 'Mobile/Lokn.iOS/bin' ), ( Join-Path $RepoRoot 'Mobile/Lokn.iOS/obj' ) -ErrorAction Ignore
}
Write-Host "Building Loom for $(if ( $Device ) { 'the iPhone' } else { 'the iOS simulator' })..."
dotnet build $project -c $configuration -r $runtime -nologo -v q "-p:LoknGooPath=$goo" @signing
if ( $LASTEXITCODE -ne 0 )
{
	Fail 'The app did not build.'
}
New-Item -ItemType Directory -Force ( Split-Path -Parent $gooStamp ) | Out-Null
Set-Content $gooStamp $gooIdentity

$app = Get-ChildItem ( Join-Path $RepoRoot "Mobile/Lokn.iOS/bin/$configuration" ) -Recurse -Directory -Filter 'Lokn.iOS.app' |
	Where-Object { $_.FullName -like "*$runtime*" } | Select-Object -First 1
if ( -not $app )
{
	Fail 'The build made no Lokn.iOS.app.'
}
if ( $NoRun )
{
	Write-Host $app.FullName
	Write-Host 'IOS BUILT'
	exit 0
}

if ( $Device )
{
	xcrun devicectl device install app --device $udid $app.FullName
	if ( $LASTEXITCODE -ne 0 )
	{
		Fail "The app did not install on $($phone.deviceProperties.name): unlock it, and turn on Settings > Privacy & Security > Developer Mode."
	}

	Write-Host "IOS RUNNING on $($phone.deviceProperties.name)"
	# devicectl hands the app the variables that start with DEVICECTL_CHILD_, without the prefix.
	$env:DEVICECTL_CHILD_LOKN_OPEN = $Open
	xcrun devicectl device process launch --device $udid --terminate-existing --console dev.lokn.ios
	exit 0
}

# The simulator asked for, by any name, else the booted iPhone, else the newest iPhone of the newest runtime.
$runtimes = ( xcrun simctl list devices available -j | ConvertFrom-Json ).devices.PSObject.Properties |
	Where-Object { $_.Name -like '*iOS*' } | Sort-Object Name -Descending
$iphones = @( $runtimes | ForEach-Object { $_.Value } | Where-Object { $_.name -like 'iPhone*' } )
$device = if ( $Simulator ) { $runtimes | ForEach-Object { $_.Value } | Where-Object { $_.name -eq $Simulator } | Select-Object -First 1 }
	elseif ( $iphones | Where-Object { $_.state -eq 'Booted' } ) { $iphones | Where-Object { $_.state -eq 'Booted' } | Select-Object -First 1 }
	else { $iphones | Select-Object -First 1 }
if ( -not $device )
{
	Fail 'No iPhone simulator is installed: run xcodebuild -downloadPlatform iOS.'
}
if ( $device.state -ne 'Booted' )
{
	xcrun simctl boot $device.udid
	if ( $LASTEXITCODE -ne 0 )
	{
		Fail "The simulator $($device.name) did not boot."
	}
	xcrun simctl bootstatus $device.udid *> $null
}
if ( $Show )
{
	# Xcode 27 replaced the Simulator app with Device Hub, which lists the booted simulators.
	$developer = xcode-select -p
	$hub = Join-Path ( Split-Path -Parent $developer ) 'Applications/DeviceHub.app'
	if ( Test-Path $hub ) { open $hub } else { open -a Simulator --args -CurrentDeviceUDID $device.udid }
}

xcrun simctl install $device.udid $app.FullName
if ( $LASTEXITCODE -ne 0 )
{
	Fail "The app did not install on $($device.name)."
}

Write-Host "IOS RUNNING on $($device.name)"
# simctl hands the app the variables that start with SIMCTL_CHILD_, without the prefix.
$env:SIMCTL_CHILD_LOKN_OPEN = $Open
xcrun simctl launch --console-pty --terminate-running-process $device.udid dev.lokn.ios

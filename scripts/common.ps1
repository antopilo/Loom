# Shared helpers for the Lokn scripts. Dot-source this file; do not run it directly.

$ErrorActionPreference = 'Stop'
$RepoRoot = Split-Path -Parent $PSScriptRoot

# Returns the Lokn processes that were started from this checkout's build output.
# Builds from before the rename to Loom still run as Lokn.exe, and must be found so a restart closes them first.
function Get-RunningLokn
{
	Get-Process Loom, Lokn -ErrorAction Ignore | Where-Object {
		$_.Path -and $_.Path.StartsWith( $RepoRoot, [StringComparison]::OrdinalIgnoreCase )
	}
}

# Returns the build configurations whose output a running Lokn has locked.
function Get-LockedConfiguration
{
	# bin\<Configuration>\net10.0\Loom.exe, or bin/<Configuration>/net10.0/Loom on macOS
	Get-RunningLokn | ForEach-Object { Split-Path -Leaf ( Split-Path -Parent ( Split-Path -Parent $_.Path ) ) }
}

# Picks a configuration that can be built: the requested one, or whichever a running Lokn is not using.
function Resolve-Configuration( [string] $Requested )
{
	$locked = @( Get-LockedConfiguration )
	if ( $Requested )
	{
		if ( $locked -contains $Requested )
		{
			throw "Lokn is running from the $Requested build, so it cannot be rebuilt. Omit -Configuration, or run scripts/run.ps1 -Restart."
		}

		return $Requested
	}

	if ( $locked -contains 'Release' )
	{
		return 'Debug'
	}

	return 'Release'
}

# Returns the runtime a publish and the installer build for: win-x64, or osx-arm64 on a Mac (Goo runs on Apple silicon only).
function Get-LoknRuntime
{
	if ( $IsMacOS ) { 'osx-arm64' } else { 'win-x64' }
}

# Returns the release version, the Version in Lokn.csproj.
function Get-LoknVersion
{
	( [xml]( Get-Content "$RepoRoot/Lokn.csproj" -Raw ) ).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}

# Returns the certificate Loom.app is signed with: $env:LOOM_MAC_SIGN_IDENTITY, such as 'Developer ID Application: Name (TEAMID)',
# or '-' for an ad hoc signature, which runs on the Mac that built it and, once the user allows it, on others.
function Get-MacSigningIdentity
{
	if ( $env:LOOM_MAC_SIGN_IDENTITY ) { $env:LOOM_MAC_SIGN_IDENTITY } else { '-' }
}

# Starts a program on macOS in a session of its own, with no terminal, and returns its process ID: it outlives this script, its terminal, and
# Lokn stopping the processes of an agent's terminal. perl, which macOS includes, forks, starts the session and runs the program.
function Start-Detached( [string] $FilePath, [string[]] $ArgumentList, [string] $WorkingDirectory )
{
	$detach = 'use POSIX "setsid"; my $folder = shift; my $id = fork; die "fork: $!" unless defined $id; if ( $id ) { print "$id\n"; exit 0 } ' +
		'setsid; chdir $folder or die; open STDIN, "<", "/dev/null"; open STDOUT, ">", "/dev/null"; open STDERR, ">&", \*STDOUT; exec { $ARGV[0] } @ARGV'
	$id = /usr/bin/perl -e $detach $WorkingDirectory $FilePath @ArgumentList
	if ( $LASTEXITCODE -ne 0 -or -not $id )
	{
		throw "Could not start $FilePath."
	}

	return [int]$id
}

# Asks a running Lokn to close its window normally, so it saves its state; returns whether the request was delivered.
# macOS has no main window handle to close, so the app is asked to quit, as Quit in its Dock menu does: AppKit sends it the quit Apple event.
function Request-LoknClose( [Diagnostics.Process] $Process )
{
	if ( -not $IsMacOS )
	{
		return $Process.CloseMainWindow()
	}

	if ( -not ( 'Lokn.Scripts.MacApplication' -as [type] ) )
	{
		Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace Lokn.Scripts
{
	public static class MacApplication
	{
		[DllImport( "/usr/lib/libobjc.A.dylib" )]
		private static extern IntPtr objc_getClass( string name );

		[DllImport( "/usr/lib/libobjc.A.dylib" )]
		private static extern IntPtr sel_registerName( string name );

		[DllImport( "/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend" )]
		private static extern IntPtr SendInt( IntPtr receiver, IntPtr selector, int value );

		[DllImport( "/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend" )]
		[return: MarshalAs( UnmanagedType.I1 )]
		private static extern bool SendBool( IntPtr receiver, IntPtr selector );

		public static bool Terminate( int processId )
		{
			NativeLibrary.Load( "/System/Library/Frameworks/AppKit.framework/AppKit" );
			var application = SendInt( objc_getClass( "NSRunningApplication" ), sel_registerName( "runningApplicationWithProcessIdentifier:" ), processId );
			return application != IntPtr.Zero && SendBool( application, sel_registerName( "terminate" ) );
		}
	}
}
'@
	}

	return [Lokn.Scripts.MacApplication]::Terminate( $Process.Id )
}

using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Foundation;

namespace Lokn.iOS;

/// <summary>Finds the native libraries Goo and the app import by name in the frameworks the app embeds, since iOS keeps them in the bundle's Frameworks
/// folder.</summary>
internal static class NativeLibraries
{
	/// <summary>Names the Swift framework that reaches ActivityKit for the Live Activity (<see cref="IosLiveActivity"/>).</summary>
	internal const string LiveActivity = "LoomLiveActivity";

	/// <summary>Maps the library names Goo imports, MoltenVK and the Live Activity's framework to the frameworks that hold them.</summary>
	private static readonly Dictionary<string, string> Frameworks = new( StringComparer.Ordinal )
	{
		["goo-harfbuzz"] = "goo-harfbuzz",
		["goo-harfbuzz-gpu"] = "goo-harfbuzz-gpu",
		[LiveActivity] = LiveActivity,
		["MoltenVK"] = "MoltenVK",
	};

	/// <summary>Resolves the names the runtime cannot find itself, once at launch, before Goo shapes any text.</summary>
	internal static void Register() => AssemblyLoadContext.Default.ResolvingUnmanagedDll += Resolve;

	/// <summary>Gets the path of a framework's binary in the app bundle.</summary>
	/// <param name="name">The framework's name, such as <c>MoltenVK</c>.</param>
	internal static string GetFrameworkBinary( string name ) => Path.Combine( NSBundle.MainBundle.PrivateFrameworksPath ?? "", $"{name}.framework", name );

	/// <summary>Loads a framework for a library name Goo imports, such as <c>goo-harfbuzz</c> or <c>libgoo-harfbuzz.dylib</c>; zero for any other name.</summary>
	private static nint Resolve( Assembly assembly, string name )
	{
		var key = Path.GetFileNameWithoutExtension( name );
		if ( key.StartsWith( "lib", StringComparison.Ordinal ) && !Frameworks.ContainsKey( key ) )
			key = key[3..];
		return Frameworks.TryGetValue( key, out var framework ) && NativeLibrary.TryLoad( GetFrameworkBinary( framework ), out var handle ) ? handle : 0;
	}
}

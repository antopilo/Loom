using Foundation;
using UIKit;

namespace Lokn.iOS;

/// <summary>Prepares the process before any scene connects: the native libraries Goo loads by name. Scenes come from the manifest in Info.plist,
/// whose delegate is <see cref="SceneDelegate"/>.</summary>
[Register( "AppDelegate" )]
public sealed class AppDelegate : UIApplicationDelegate
{
	/// <summary>Points Goo's native library names at the frameworks the app embeds, and writes every managed exception that reaches UIKit to the
	/// console, since UIKit only aborts on it without the managed message.</summary>
	/// <param name="application">The application.</param>
	/// <param name="launchOptions">The launch options.</param>
	/// <returns>True: the launch goes on.</returns>
	public override bool FinishedLaunching( UIApplication application, NSDictionary? launchOptions )
	{
		ObjCRuntime.Runtime.MarshalManagedException += ( _, args ) => Console.Error.WriteLine( $"UNHANDLED {args.Exception}" );
		NativeLibraries.Register();
		// Goo's last fallbacks, sans-serif and, on any system but Windows and macOS, Noto Color Emoji, come from system font folders it does not
		// know on iOS; they are registered here as San Francisco and Apple Color Emoji until Goo resolves iOS faces itself.
		Lokn.Core.SystemFonts.Register( "sans-serif", 400, false, "segoeui.ttf" );
		Lokn.Core.SystemFonts.Register( "Noto Color Emoji", 400, false, "seguiemj.ttf" );
		return true;
	}
}

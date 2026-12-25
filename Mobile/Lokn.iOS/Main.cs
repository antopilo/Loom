using UIKit;

namespace Lokn.iOS;

/// <summary>Starts Loom for iPhone.</summary>
public static class Program
{
	/// <summary>Hands the process to UIKit, which creates <see cref="AppDelegate"/> and, through the scene manifest, <see cref="SceneDelegate"/>.</summary>
	/// <param name="args">The launch arguments.</param>
	public static void Main( string[] args ) => UIApplication.Main( args, null, typeof( AppDelegate ) );
}

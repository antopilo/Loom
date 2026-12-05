namespace Lokn.Modules.Remote;

/// <summary>Shows the control bar while an agent uses this computer's windows: the bar with Stop, the frame around the agent's window and the mark
/// around the pointer, on Windows (<see cref="ControlBar"/>) and macOS (<see cref="MacControlBar"/>).</summary>
/// <remarks>Its members may be called from any thread. The stop callback the bar was made with runs on the bar's own thread.</remarks>
internal interface IControlBar : IDisposable
{
	/// <summary>Shows the bar, or updates it, for an agent that uses a window.</summary>
	/// <param name="title">The window's title.</param>
	/// <param name="window">The window, whose screen the bar shows on.</param>
	void Show( string title, long window );

	/// <summary>Hides the bar and gives Esc back to the apps.</summary>
	void Hide();

	/// <summary>Starts a ripple at the pointer, for a click the agent made.</summary>
	void Pulse();
}

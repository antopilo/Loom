using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Goo;

namespace Lokn.Tests;

/// <summary>Drives a UI check on a worker thread while <see cref="Application.Run(Window)"/> runs the real event loop.</summary>
internal sealed class UiTestLoop
{
	/// <summary>Defines how long one frame wait may block when the window is idle, in milliseconds.</summary>
	private const int IdleFrameWaitMs = 50;

	/// <summary>Tracks the thread running <see cref="Application.Run(Window)"/>.</summary>
	private readonly int _uiThread;

	/// <summary>Creates a loop bound to the calling UI thread.</summary>
	private UiTestLoop( int uiThread ) => _uiThread = uiThread;

	/// <summary>Gets or sets the loop driving the current UI check worker thread, if any.</summary>
	[ThreadStatic]
	private static UiTestLoop? _current;

	/// <summary>Runs <paramref name="body"/> on a worker thread after <paramref name="window"/> presents its first frame, closing it on completion.</summary>
	/// <param name="window">The root window driven by <see cref="Application.Run(Window)"/>.</param>
	/// <param name="body">The check body executed off the UI thread.</param>
	internal static void Run( Window window, Action<UiTestLoop> body )
	{
		var loop = new UiTestLoop( Environment.CurrentManagedThreadId );
		var started = 0;
		Exception? failure = null;
		Task? worker = null;
		void OnFirstFrame()
		{
			if ( Interlocked.CompareExchange( ref started, 1, 0 ) != 0 )
				return;

			window.FramePresented -= OnFirstFrame;
			worker = Task.Run( () =>
			{
				_current = loop;
				try
				{
					body( loop );
				}
				catch ( Exception error )
				{
					failure = error;
				}
				finally
				{
					_current = null;
					Application.Post( window.RequestClose );
				}
			} );
		}

		window.FramePresented += OnFirstFrame;
		Application.Run( window );
		worker?.GetAwaiter().GetResult();
		if ( failure is not null )
			ExceptionDispatchInfo.Capture( failure ).Throw();
	}

	/// <summary>Runs <paramref name="action"/> synchronously on the UI thread when inside a <see cref="Run"/> worker.</summary>
	/// <param name="action">The UI-thread operation to execute.</param>
	internal void OnUi( Action action )
	{
		if ( Environment.CurrentManagedThreadId == _uiThread )
		{
			action();
			return;
		}

		Application.InvokeAsync( action ).GetAwaiter().GetResult();
	}

	/// <summary>Runs <paramref name="func"/> synchronously on the UI thread and returns its result.</summary>
	/// <typeparam name="T">The return type.</typeparam>
	/// <param name="func">The UI-thread function to execute.</param>
	internal T OnUi<T>( Func<T> func )
	{
		T result = default!;
		OnUi( () => result = func() );
		return result;
	}

	/// <summary>Waits for up to <paramref name="frames"/> presented frames on <paramref name="window"/>, returning early when idle.</summary>
	/// <param name="window">The window to wait on.</param>
	/// <param name="frames">The maximum number of frames to wait for.</param>
	internal void Pump( Window window, int frames = 4 )
	{
		for ( var i = 0; i < frames && OnUi( () => window.IsOpen ); i++ )
		{
			using var done = new ManualResetEventSlim();
			void OnFrame() => done.Set();
			OnUi( () => window.FramePresented += OnFrame );
			try
			{
				done.Wait( IdleFrameWaitMs );
			}
			finally
			{
				OnUi( () => window.FramePresented -= OnFrame );
			}
		}
	}

	/// <summary>Waits on the current <see cref="Run"/> loop for up to <paramref name="frames"/> presented frames on <paramref name="window"/>.</summary>
	/// <param name="window">The window to wait on.</param>
	/// <param name="frames">The maximum number of frames to wait for.</param>
	internal static void PumpFrames( Window window, int frames = 4 )
	{
		if ( _current is not { } loop )
			throw new InvalidOperationException( "UI checks must run under UiTestLoop.Run so Application.Run drives the window." );

		loop.Pump( window, frames );
	}

	/// <summary>Runs <paramref name="action"/> on the active loop's UI thread, or directly when already on the UI thread.</summary>
	/// <param name="action">The UI-thread action to run.</param>
	internal static void Invoke( Action action )
	{
		if ( _current is { } loop )
			loop.OnUi( action );
		else
			action();
	}

	/// <summary>Evaluates <paramref name="func"/> on the active loop's UI thread, or directly when already on the UI thread.</summary>
	/// <typeparam name="T">The return type.</typeparam>
	/// <param name="func">The UI-thread function to evaluate.</param>
	internal static T Invoke<T>( Func<T> func ) => _current is { } loop ? loop.OnUi( func ) : func();

	/// <summary>Polls <paramref name="predicate"/> on the UI thread until it returns true or <paramref name="timeout"/> elapses.</summary>
	/// <param name="window">The window to wait on.</param>
	/// <param name="predicate">The condition evaluated on the UI thread.</param>
	/// <param name="timeout">The maximum time to wait.</param>
	/// <param name="describeFailure">Builds the failure message if the timeout elapses.</param>
	internal void PumpUntil( Window window, Func<bool> predicate, TimeSpan timeout, Func<string> describeFailure )
	{
		var timer = Stopwatch.StartNew();
		while ( !OnUi( predicate ) )
		{
			if ( timer.Elapsed > timeout )
				CoreChecks.Check( false, OnUi( describeFailure ) );

			Pump( window );
		}

		Pump( window );
	}
}

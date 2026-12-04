using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Lokn.Modules.Browser;

/// <summary>Calls the Objective-C runtime and Foundation for the WebKit pages, through <c>objc_msgSend</c> with the argument shapes they need.</summary>
/// <remarks>Apple silicon only, which is all Loom runs on: there <c>objc_msgSend</c> returns structures itself, with no <c>_stret</c> variant.
/// Call on the main thread, Goo's UI thread, inside a <see cref="Pool"/> so temporary objects are freed.</remarks>
[SupportedOSPlatform( "macos" )]
internal static unsafe partial class ObjC
{
	/// <summary>Defines the Objective-C runtime library.</summary>
	private const string Runtime = "/usr/lib/libobjc.A.dylib";

	/// <summary>Defines the C library, which holds the block runtime.</summary>
	private const string System = "/usr/lib/libSystem.B.dylib";

	/// <summary>Stores <c>objc_msgSend</c>, which every message goes through, cast to each call's shape.</summary>
	internal static readonly nint MsgSend = NativeLibrary.GetExport( NativeLibrary.Load( Runtime ), "objc_msgSend" );

	/// <summary>Stores <c>objc_msgSendSuper</c>, which calls a superclass's method.</summary>
	private static readonly nint MsgSendSuper = NativeLibrary.GetExport( NativeLibrary.Load( Runtime ), "objc_msgSendSuper" );

	/// <summary>Stores the class global blocks point to, <c>_NSConcreteGlobalBlock</c>.</summary>
	private static readonly nint GlobalBlockClass = NativeLibrary.GetExport( NativeLibrary.Load( System ), "_NSConcreteGlobalBlock" );

	/// <summary>Defines how long a freed block's memory stays, in milliseconds, for the system to release its copy.</summary>
	private const long RetiredBlockMs = 5_000;

	/// <summary>Stores freed blocks with when they were freed, until their memory goes.</summary>
	private static readonly Queue<(nint Block, long Time)> Retired = new();

	/// <summary>Caches registered selectors by name.</summary>
	private static readonly Dictionary<string, nint> Selectors = new( StringComparer.Ordinal );

	/// <summary>Caches classes by name.</summary>
	private static readonly Dictionary<string, nint> Classes = new( StringComparer.Ordinal );

	/// <summary>Returns a class by name, or zero when the system has none, such as a class of a newer macOS.</summary>
	internal static nint Class( string name )
	{
		if ( !Classes.TryGetValue( name, out var found ) )
			Classes[name] = found = objc_getClass( name );

		return found;
	}

	/// <summary>Returns a selector by name.</summary>
	internal static nint Sel( string name )
	{
		if ( !Selectors.TryGetValue( name, out var found ) )
			Selectors[name] = found = sel_registerName( name );

		return found;
	}

	/// <summary>Sends a message without arguments that returns an object or integer.</summary>
	internal static nint Send( nint receiver, string selector ) => ((delegate* unmanaged<nint, nint, nint>)MsgSend)( receiver, Sel( selector ) );

	/// <summary>Sends a message with one pointer-sized argument.</summary>
	internal static nint Send( nint receiver, string selector, nint a ) => ((delegate* unmanaged<nint, nint, nint, nint>)MsgSend)( receiver, Sel( selector ), a );

	/// <summary>Sends a message with two pointer-sized arguments.</summary>
	internal static nint Send( nint receiver, string selector, nint a, nint b ) => ((delegate* unmanaged<nint, nint, nint, nint, nint>)MsgSend)( receiver, Sel( selector ), a, b );

	/// <summary>Sends a message with three pointer-sized arguments.</summary>
	internal static nint Send( nint receiver, string selector, nint a, nint b, nint c ) =>
		((delegate* unmanaged<nint, nint, nint, nint, nint, nint>)MsgSend)( receiver, Sel( selector ), a, b, c );

	/// <summary>Sends a message with four pointer-sized arguments.</summary>
	internal static nint Send( nint receiver, string selector, nint a, nint b, nint c, nint d ) =>
		((delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint>)MsgSend)( receiver, Sel( selector ), a, b, c, d );

	/// <summary>Sends a message with five pointer-sized arguments.</summary>
	internal static nint Send( nint receiver, string selector, nint a, nint b, nint c, nint d, nint e ) =>
		((delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint, nint>)MsgSend)( receiver, Sel( selector ), a, b, c, d, e );

	/// <summary>Sends a message without arguments that returns an integer, such as an NSInteger.</summary>
	internal static long SendLong( nint receiver, string selector ) => Send( receiver, selector );

	/// <summary>Sends a message that returns a BOOL.</summary>
	internal static bool SendBool( nint receiver, string selector ) => ((delegate* unmanaged<nint, nint, byte>)MsgSend)( receiver, Sel( selector ) ) != 0;

	/// <summary>Sends a message with one pointer-sized argument that returns a BOOL.</summary>
	internal static bool SendBool( nint receiver, string selector, nint a ) => ((delegate* unmanaged<nint, nint, nint, byte>)MsgSend)( receiver, Sel( selector ), a ) != 0;

	/// <summary>Sends a message with one BOOL argument.</summary>
	internal static void SendFlag( nint receiver, string selector, bool value ) => ((delegate* unmanaged<nint, nint, byte, void>)MsgSend)( receiver, Sel( selector ), value ? (byte)1 : (byte)0 );

	/// <summary>Sends a message that returns a double, such as a CGFloat.</summary>
	internal static double SendDouble( nint receiver, string selector ) => ((delegate* unmanaged<nint, nint, double>)MsgSend)( receiver, Sel( selector ) );

	/// <summary>Sends a message with one double argument, such as a CGFloat.</summary>
	internal static void SendDouble( nint receiver, string selector, double value ) => ((delegate* unmanaged<nint, nint, double, void>)MsgSend)( receiver, Sel( selector ), value );

	/// <summary>Sends a message with one rectangle argument.</summary>
	internal static void SendRect( nint receiver, string selector, CGRect rect ) => ((delegate* unmanaged<nint, nint, CGRect, void>)MsgSend)( receiver, Sel( selector ), rect );

	/// <summary>Sends a message that returns a rectangle.</summary>
	internal static CGRect SendRectResult( nint receiver, string selector ) => ((delegate* unmanaged<nint, nint, CGRect>)MsgSend)( receiver, Sel( selector ) );

	/// <summary>Sends an initializer that takes a frame and one object, such as <c>initWithFrame:configuration:</c>.</summary>
	internal static nint SendInit( nint receiver, string selector, CGRect frame, nint argument ) =>
		((delegate* unmanaged<nint, nint, CGRect, nint, nint>)MsgSend)( receiver, Sel( selector ), frame, argument );

	/// <summary>Sends a message with a point and a view that returns a point, such as <c>convertPoint:toView:</c>.</summary>
	internal static CGPoint SendPoint( nint receiver, string selector, CGPoint point, nint view ) =>
		((delegate* unmanaged<nint, nint, CGPoint, nint, CGPoint>)MsgSend)( receiver, Sel( selector ), point, view );

	/// <summary>Calls the superclass's implementation of a method that takes no arguments and returns a BOOL.</summary>
	internal static bool SendSuperBool( nint receiver, nint superclass, string selector )
	{
		var super = new Super { Receiver = receiver, Class = superclass };
		return ((delegate* unmanaged<Super*, nint, byte>)MsgSendSuper)( &super, Sel( selector ) ) != 0;
	}

	/// <summary>Creates an NSString, autoreleased.</summary>
	internal static nint String( string text )
	{
		fixed ( char* characters = text )
			return ((delegate* unmanaged<nint, nint, char*, nint, nint>)MsgSend)( Class( "NSString" ), Sel( "stringWithCharacters:length:" ), characters, text.Length );
	}

	/// <summary>Reads an NSString, or returns null for nil.</summary>
	internal static string? ReadString( nint text ) => text == 0 ? null : Marshal.PtrToStringUTF8( Send( text, "UTF8String" ) );

	/// <summary>Reads an NSURL's absolute string, or returns null for nil.</summary>
	internal static string? ReadUrl( nint url ) => url == 0 ? null : ReadString( Send( url, "absoluteString" ) );

	/// <summary>Creates an NSURL from an address, autoreleased, or returns zero when it is not one.</summary>
	internal static nint Url( string address ) => Send( Class( "NSURL" ), "URLWithString:", String( address ) );

	/// <summary>Creates a file NSURL from a path, autoreleased.</summary>
	internal static nint FileUrl( string path ) => Send( Class( "NSURL" ), "fileURLWithPath:", String( path ) );

	/// <summary>Creates an NSNumber holding a BOOL, autoreleased.</summary>
	internal static nint Boolean( bool value ) => ((delegate* unmanaged<nint, nint, byte, nint>)MsgSend)( Class( "NSNumber" ), Sel( "numberWithBool:" ), value ? (byte)1 : (byte)0 );

	/// <summary>Copies an NSData's bytes.</summary>
	internal static byte[] ReadData( nint data )
	{
		var length = (int)Send( data, "length" );
		var bytes = new byte[length];
		Marshal.Copy( Send( data, "bytes" ), bytes, 0, length );
		return bytes;
	}

	/// <summary>Reports whether an object is an instance of a class or one of its subclasses.</summary>
	internal static bool IsKindOf( nint instance, string className ) => instance != 0 && Class( className ) is var type and not 0 && SendBool( instance, "isKindOfClass:", type );

	/// <summary>Reports whether an object answers a message, such as a method only newer systems have.</summary>
	internal static bool RespondsTo( nint instance, string selector ) => instance != 0 && SendBool( instance, "respondsToSelector:", Sel( selector ) );

	/// <summary>Retains an object and returns it.</summary>
	internal static nint Retain( nint instance ) => instance == 0 ? 0 : Send( instance, "retain" );

	/// <summary>Releases an object.</summary>
	internal static void Release( nint instance )
	{
		if ( instance != 0 )
			Send( instance, "release" );
	}

	/// <summary>Describes an NSError: its localized description.</summary>
	internal static string DescribeError( nint error ) => ReadString( Send( error, "localizedDescription" ) ) ?? "Unknown error";

	/// <summary>Defines a class at runtime with methods whose implementations are unmanaged function pointers, under a name unique to this load of the
	/// module, since a class cannot be defined twice and a reloaded module brings new implementations.</summary>
	/// <param name="superclass">The superclass's name.</param>
	/// <param name="name">The name's start.</param>
	/// <param name="protocols">The protocols the class adopts.</param>
	/// <param name="methods">Each method's selector, implementation and type encoding.</param>
	internal static nint DefineClass( string superclass, string name, string[] protocols, (string Selector, nint Implementation, string Types)[] methods )
	{
		var type = objc_allocateClassPair( Class( superclass ), $"{name}_{Guid.NewGuid():N}", 0 );
		foreach ( var protocol in protocols )
		{
			if ( objc_getProtocol( protocol ) is var found and not 0 )
				class_addProtocol( type, found );
		}

		foreach ( var (selector, implementation, types) in methods )
			class_addMethod( type, Sel( selector ), implementation, types );
		objc_registerClassPair( type );
		return type;
	}

	/// <summary>Creates a block that Objective-C code calls, whose invoke function finds its managed callback through <see cref="ReadBlockTarget"/>.</summary>
	/// <param name="invoke">The block's unmanaged invoke function; its first argument is the block.</param>
	/// <param name="target">The callback, kept alive until <see cref="FreeBlock"/>, or null for a block that needs none.</param>
	/// <remarks>The block claims to be global, so the runtime never copies or frees it: it lives until <see cref="FreeBlock"/>, which a one-shot
	/// completion calls once it ran.</remarks>
	internal static nint CreateBlock( nint invoke, object? target )
	{
		while ( Retired.TryPeek( out var retired ) && Environment.TickCount64 - retired.Time > RetiredBlockMs )
		{
			Retired.Dequeue();
			NativeMemory.Free( (void*)retired.Block );
		}

		var block = (BlockLiteral*)NativeMemory.AllocZeroed( (nuint)sizeof( BlockLiteral ) );
		block->Isa = GlobalBlockClass;
		block->Flags = 1 << 28;
		block->Invoke = invoke;
		block->Descriptor = (nint)(&block->Reserved);
		block->Size = (nuint)sizeof( BlockLiteral );
		block->Target = target is null ? 0 : GCHandle.ToIntPtr( GCHandle.Alloc( target ) );
		return (nint)block;
	}

	/// <summary>Reads the managed callback a block made by <see cref="CreateBlock"/> holds.</summary>
	internal static object? ReadBlockTarget( nint block ) => ((BlockLiteral*)block)->Target is var target and not 0 ? GCHandle.FromIntPtr( target ).Target : null;

	/// <summary>Frees a block made by <see cref="CreateBlock"/>: its callback at once, its memory a while later, since the code that called it may still
	/// release its copy after the call returns, which reads the block.</summary>
	internal static void FreeBlock( nint block )
	{
		var literal = (BlockLiteral*)block;
		if ( literal->Target != 0 )
			GCHandle.FromIntPtr( literal->Target ).Free();
		literal->Target = 0;
		Retired.Enqueue( (block, Environment.TickCount64) );
	}

	/// <summary>Calls a block the system passed with one pointer-sized argument, such as a decision handler.</summary>
	internal static void CallBlock( nint block, nint argument ) => ((delegate* unmanaged<nint, nint, void>)((BlockLiteral*)block)->Invoke)( block, argument );

	/// <summary>Copies a block the system passed, so it can be called after the method that received it returned.</summary>
	internal static nint CopyBlock( nint block ) => _Block_copy( block );

	/// <summary>Releases a block copied with <see cref="CopyBlock"/>.</summary>
	internal static void ReleaseBlock( nint block ) => _Block_release( block );

	/// <summary>Gets or sets Goo's UI thread context, which callbacks from the system run in, so their awaits come back to the UI thread.</summary>
	internal static SynchronizationContext? UiContext { get; set; }

	/// <summary>Enters a callback from the system: starts an autorelease pool and runs in Goo's UI context until disposed.</summary>
	/// <remarks>The system calls back from inside SDL's event loop, where Goo's context is not current.</remarks>
	internal static Callback EnterCallback()
	{
		var previous = SynchronizationContext.Current;
		SynchronizationContext.SetSynchronizationContext( UiContext ?? previous );
		return new( objc_autoreleasePoolPush(), previous );
	}

	/// <summary>Leaves a callback from the system when disposed.</summary>
	/// <param name="token">The pool, from <c>objc_autoreleasePoolPush</c>.</param>
	/// <param name="previous">The context current before.</param>
	internal readonly struct Callback( nint token, SynchronizationContext? previous ) : IDisposable
	{
		/// <summary>Drains the pool and restores the context.</summary>
		public void Dispose()
		{
			objc_autoreleasePoolPop( token );
			SynchronizationContext.SetSynchronizationContext( previous );
		}
	}

	/// <summary>Starts an autorelease pool, which <see cref="Pool.Dispose"/> drains.</summary>
	internal static Pool StartPool() => new( objc_autoreleasePoolPush() );

	/// <summary>Drains an autorelease pool when disposed.</summary>
	/// <param name="token">The pool, from <c>objc_autoreleasePoolPush</c>.</param>
	internal readonly struct Pool( nint token ) : IDisposable
	{
		/// <summary>Drains the pool.</summary>
		public void Dispose() => objc_autoreleasePoolPop( token );
	}

	/// <summary>Mirrors <c>struct objc_super</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct Super
	{
		/// <summary>The receiving instance.</summary>
		public nint Receiver;

		/// <summary>The class whose implementation runs.</summary>
		public nint Class;
	}

	/// <summary>Mirrors a block literal with its descriptor inline and one managed callback after it.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct BlockLiteral
	{
		/// <summary>The block's class.</summary>
		public nint Isa;

		/// <summary>The block flags.</summary>
		public int Flags;

		/// <summary>Reserved.</summary>
		public int Reserved2;

		/// <summary>The invoke function.</summary>
		public nint Invoke;

		/// <summary>The descriptor, which points at <see cref="Reserved"/>.</summary>
		public nint Descriptor;

		/// <summary>The managed callback's handle.</summary>
		public nint Target;

		/// <summary>The descriptor's reserved field.</summary>
		public nuint Reserved;

		/// <summary>The descriptor's size field.</summary>
		public nuint Size;
	}

	/// <summary>Finds a class.</summary>
	[LibraryImport( Runtime, StringMarshalling = StringMarshalling.Utf8 )]
	private static partial nint objc_getClass( string name );

	/// <summary>Registers a selector.</summary>
	[LibraryImport( Runtime, StringMarshalling = StringMarshalling.Utf8 )]
	private static partial nint sel_registerName( string name );

	/// <summary>Starts a class definition.</summary>
	[LibraryImport( Runtime, StringMarshalling = StringMarshalling.Utf8 )]
	private static partial nint objc_allocateClassPair( nint superclass, string name, nint extraBytes );

	/// <summary>Finishes a class definition.</summary>
	[LibraryImport( Runtime )]
	private static partial void objc_registerClassPair( nint type );

	/// <summary>Adds a method to a class being defined.</summary>
	[LibraryImport( Runtime, StringMarshalling = StringMarshalling.Utf8 )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static partial bool class_addMethod( nint type, nint selector, nint implementation, string types );

	/// <summary>Adds a protocol to a class being defined.</summary>
	[LibraryImport( Runtime )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static partial bool class_addProtocol( nint type, nint protocol );

	/// <summary>Finds a protocol.</summary>
	[LibraryImport( Runtime, StringMarshalling = StringMarshalling.Utf8 )]
	private static partial nint objc_getProtocol( string name );

	/// <summary>Starts an autorelease pool.</summary>
	[LibraryImport( Runtime )]
	private static partial nint objc_autoreleasePoolPush();

	/// <summary>Drains an autorelease pool.</summary>
	[LibraryImport( Runtime )]
	private static partial void objc_autoreleasePoolPop( nint token );

	/// <summary>Copies a block.</summary>
	[LibraryImport( System )]
	private static partial nint _Block_copy( nint block );

	/// <summary>Releases a copied block.</summary>
	[LibraryImport( System )]
	private static partial void _Block_release( nint block );
}

/// <summary>Mirrors CGPoint.</summary>
/// <param name="X">The horizontal coordinate.</param>
/// <param name="Y">The vertical coordinate.</param>
[StructLayout( LayoutKind.Sequential )]
internal readonly record struct CGPoint( double X, double Y );

/// <summary>Mirrors CGSize.</summary>
/// <param name="Width">The width.</param>
/// <param name="Height">The height.</param>
[StructLayout( LayoutKind.Sequential )]
internal readonly record struct CGSize( double Width, double Height );

/// <summary>Mirrors CGRect.</summary>
/// <param name="Origin">The origin.</param>
/// <param name="Size">The size.</param>
[StructLayout( LayoutKind.Sequential )]
internal readonly record struct CGRect( CGPoint Origin, CGSize Size )
{
	/// <summary>Creates a rectangle from its edges' numbers.</summary>
	internal CGRect( double x, double y, double width, double height ) : this( new CGPoint( x, y ), new CGSize( width, height ) )
	{
	}
}

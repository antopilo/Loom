using System.Runtime.InteropServices;
using Goo;
using UIKit;

namespace Lokn.iOS;

/// <summary>Connects a Goo window to a <see cref="GooView"/>: Vulkan through MoltenVK on the view's Metal layer, frame requests, the keyboard and the
/// clipboard.</summary>
/// <param name="view">The view the window draws in.</param>
internal sealed class GooHost( GooView view ) : EmbeddedWindowHost
{
	/// <summary>Defines <c>VK_STRUCTURE_TYPE_METAL_SURFACE_CREATE_INFO_EXT</c>.</summary>
	private const uint MetalSurfaceCreateInfoType = 1000217000;

	/// <summary>Holds the loaded MoltenVK framework, or zero.</summary>
	private nint _library;

	/// <summary>Asks the view for a frame; Goo calls it from any thread.</summary>
	protected override void RequestFrame() => view.RequestFrame();

	/// <summary>Shows the keyboard as an editor gains focus: the view takes it once Goo's input dispatch is done.</summary>
	protected override bool StartTextInput()
	{
		view.SetTextInput( true );
		return true;
	}

	/// <summary>Hides the keyboard as focus leaves the editor.</summary>
	protected override void StopTextInput() => view.SetTextInput( false );

	/// <summary>Remembers the caret's area, for the keyboard to place its candidates and suggestions by.</summary>
	protected override bool SetImeArea( int x, int y, int width, int height, int cursor )
	{
		view.SetCaretArea( x, y, width, height );
		return true;
	}

	/// <summary>Loads MoltenVK from the app's frameworks; it is both the Vulkan loader and the driver here.</summary>
	protected override bool LoadVulkanLibrary() => NativeLibrary.TryLoad( NativeLibraries.GetFrameworkBinary( "MoltenVK" ), out _library );

	/// <summary>Gets MoltenVK's <c>vkGetInstanceProcAddr</c>.</summary>
	protected override nint GetVulkanGetInstanceProcAddr() => NativeLibrary.GetExport( _library, "vkGetInstanceProcAddr" );

	/// <summary>Releases MoltenVK.</summary>
	protected override void UnloadVulkanLibrary()
	{
		if ( _library != 0 )
			NativeLibrary.Free( _library );
		_library = 0;
	}

	/// <summary>Names the instance extensions a Metal layer's surface needs.</summary>
	protected override string[] GetVulkanInstanceExtensions() => ["VK_KHR_surface", "VK_EXT_metal_surface"];

	/// <summary>Gets the view's Metal layer.</summary>
	protected override nint GetNativeHandle() => view.MetalLayer.Handle;

	/// <summary>Sizes the swapchain as the view asks, in pixels, as the Metal layer's drawable size is.</summary>
	protected override bool PreferRequestedFramebufferExtent() => true;

	/// <summary>Creates the Vulkan surface of the view's Metal layer with <c>vkCreateMetalSurfaceEXT</c>.</summary>
	protected override unsafe bool CreateVulkanSurface( nint instance, out ulong surface )
	{
		surface = 0;
		var get = (delegate* unmanaged[Cdecl]<nint, byte*, nint>)GetVulkanGetInstanceProcAddr();
		if ( get is null )
			return false;

		fixed ( byte* name = "vkCreateMetalSurfaceEXT\0"u8 )
		{
			var create = (delegate* unmanaged[Cdecl]<nint, MetalSurfaceCreateInfo*, nint, ulong*, int>)get( instance, name );
			if ( create is null )
				return false;

			var info = new MetalSurfaceCreateInfo { Type = MetalSurfaceCreateInfoType, Layer = view.MetalLayer.Handle };
			ulong created = 0;
			var result = create( instance, &info, 0, &created );
			surface = created;
			return result == 0;
		}
	}

	/// <summary>Destroys a surface <see cref="CreateVulkanSurface"/> made.</summary>
	protected override unsafe void DestroyVulkanSurface( nint instance, ulong surface )
	{
		var get = (delegate* unmanaged[Cdecl]<nint, byte*, nint>)GetVulkanGetInstanceProcAddr();
		if ( get is null )
			return;

		fixed ( byte* name = "vkDestroySurfaceKHR\0"u8 )
		{
			var destroy = (delegate* unmanaged[Cdecl]<nint, ulong, nint, void>)get( instance, name );
			if ( destroy is not null )
				destroy( instance, surface, 0 );
		}
	}

	/// <summary>Reads the general pasteboard's text.</summary>
	protected override ClipboardTextResult ReadClipboardText() => UIPasteboard.General.String is { Length: > 0 } text
		? new ClipboardTextResult( ClipboardReadStatus.Success, text )
		: new ClipboardTextResult( ClipboardReadStatus.Empty );

	/// <summary>Writes text to the general pasteboard.</summary>
	protected override ClipboardWriteResult WriteClipboardText( string value )
	{
		UIPasteboard.General.String = value;
		return new ClipboardWriteResult( DataTransferStatus.Success );
	}

	/// <summary>Mirrors <c>VkMetalSurfaceCreateInfoEXT</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct MetalSurfaceCreateInfo
	{
		/// <summary>The structure type.</summary>
		public uint Type;

		/// <summary>The next structure in the chain, none here.</summary>
		public nint Next;

		/// <summary>Reserved flags.</summary>
		public uint Flags;

		/// <summary>The <c>CAMetalLayer</c>.</summary>
		public nint Layer;
	}
}

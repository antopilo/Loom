using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Goo;
using Goo.Embedding;
using Microsoft.Win32.SafeHandles;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.System;
using Windows.UI.Composition;
using WinRT;

namespace Lokn.Modules.Browser;

/// <summary>Captures a WebView2 composition controller offscreen via WinRT <see cref="Compositor"/> and <see cref="GraphicsCaptureItem.CreateFromVisual"/>,
/// copying each frame on the GPU into a ring of shared D3D11 NT textures published to a Goo <see cref="GpuSurfaceSession"/>.</summary>
[SupportedOSPlatform( "windows10.0.19041.0" )]
internal sealed unsafe class WebView2GpuBridge : IDisposable
{
	/// <summary>Vulkan BGRA8 UNORM format enum value.</summary>
	private const int VkFormatB8G8R8A8Unorm = 44;

	/// <summary>Vulkan general image layout enum value.</summary>
	private const int VkImageLayoutGeneral = 1;

	/// <summary>Vulkan external queue family index constant.</summary>
	private const int VkQueueFamilyExternal = -2;

	/// <summary>Vulkan sampled image usage flag.</summary>
	private const int VkImageUsageSampledBit = 4;

	/// <summary>DXGI BGRA8 UNORM format enum value.</summary>
	private const int DxgiFormatB8G8R8A8Unorm = 87;

	/// <summary>Number of shared textures kept in the copy ring.</summary>
	private const int RingCount = 3;

	/// <summary>Initial visual and capture pool edge length in pixels.</summary>
	private const int InitialSize = 64;

	/// <summary>IID for <c>IDXGIFactory1</c>.</summary>
	private static readonly Guid IidDxgiFactory1 = new( "50c83a1c-e072-4c48-87b0-3630fa36a6d0" );

	/// <summary>IID for <c>IDXGIDevice</c>.</summary>
	private static readonly Guid IidDxgiDevice = new( "54ec77fa-1377-44e6-8c32-88fd5f44c84c" );

	/// <summary>IID for <c>ID3D11Device5</c>.</summary>
	private static readonly Guid IidD3d11Device5 = new( "8ffde202-a0e7-45df-9e01-e837801b5ea0" );

	/// <summary>IID for <c>ID3D11DeviceContext4</c>.</summary>
	private static readonly Guid IidD3d11Context4 = new( "917600da-f58c-4c33-98d8-3e15b390fa24" );

	/// <summary>IID for <c>ID3D11Texture2D</c>.</summary>
	private static readonly Guid IidD3d11Texture2D = new( "6f15aaf2-d208-4e89-9ab4-489535d34f9c" );

	/// <summary>IID for <c>IDXGIResource1</c>.</summary>
	private static readonly Guid IidDxgiResource1 = new( "30961379-4609-4a41-998e-54fe567ee0c1" );

	/// <summary>IID for <c>ID3D11Fence</c>.</summary>
	private static readonly Guid IidD3d11Fence = new( "affde9d1-1df7-4bb7-8a34-0f46251dab80" );

	/// <summary>IID for <c>IDirect3DDxgiInterfaceAccess</c>.</summary>
	private static readonly Guid IidDxgiInterfaceAccess = new( "a9b3d012-3df2-4ee3-b8d1-8695f457d3c1" );

	/// <summary>Retains the WinRT dispatcher queue controller created once for the UI thread.</summary>
	private static nint s_dispatcherQueueController;

	/// <summary>Retains the shared WinRT compositor bound to the UI thread.</summary>
	private static Compositor? s_compositor;

	/// <summary>Holds the Goo GPU surface session receiving published frames.</summary>
	private readonly GpuSurfaceSession _gpuSession;

	/// <summary>Posts capture pump work onto the UI thread.</summary>
	private readonly Action<Action> _postToUi;

	/// <summary>Holds the WinRT D3D11 device backing the capture frame pool.</summary>
	private readonly IDirect3DDevice _winrtDevice;

	/// <summary>Holds the root visual captured by Windows Graphics Capture.</summary>
	private readonly ContainerVisual _rootVisual;

	/// <summary>Holds the child visual targeted by WebView2 composition.</summary>
	private readonly ContainerVisual _webVisual;

	/// <summary>Holds the COM wrapper passed to <c>RootVisualTarget</c>.</summary>
	private readonly object _visualTargetRcw;

	/// <summary>Keeps the capture item alive while the session is active.</summary>
	private readonly GraphicsCaptureItem _item;

	/// <summary>Holds the free-threaded capture frame pool.</summary>
	private readonly Direct3D11CaptureFramePool _pool;

	/// <summary>Holds the active graphics capture session.</summary>
	private readonly GraphicsCaptureSession _captureSession;

	/// <summary>Stores the ring of shared D3D11 and imported Vulkan textures.</summary>
	private readonly RingSlot?[] _ring = new RingSlot?[RingCount];

	/// <summary>Holds the native <c>ID3D11Device5</c> pointer.</summary>
	private nint _d3dDevice;

	/// <summary>Holds the native <c>ID3D11DeviceContext4</c> pointer.</summary>
	private nint _d3dContext;

	/// <summary>Holds the shared <c>ID3D11Fence</c> pointer, or 0 when unavailable.</summary>
	private nint _fence;

	/// <summary>Holds the NT handle for <see cref="_fence"/>.</summary>
	private SafeFileHandle? _sharedFenceHandle;

	/// <summary>Tracks the last timeline fence value signaled on the D3D11 context.</summary>
	private ulong _fenceValue;

	/// <summary>Tracks the current frame pool dimensions.</summary>
	private SizeInt32 _poolSize;

	/// <summary>Tracks the current texture ring width in pixels.</summary>
	private int _ringWidth;

	/// <summary>Tracks the current texture ring height in pixels.</summary>
	private int _ringHeight;

	/// <summary>Tracks the requested visual width in pixels.</summary>
	private int _targetWidth = InitialSize;

	/// <summary>Tracks the requested visual height in pixels.</summary>
	private int _targetHeight = InitialSize;

	/// <summary>Coalesces frame-arrived callbacks to one queued UI pump.</summary>
	private int _pumpQueued;

	/// <summary>Tracks whether <see cref="Dispose"/> has run.</summary>
	private bool _disposed;

	/// <summary>Creates a bridge from initialized capture, D3D11, visual, and GPU surface resources and starts capture.</summary>
	private WebView2GpuBridge(
		GpuSurfaceSession gpuSession,
		Action<Action> postToUi,
		nint d3dDevice,
		nint d3dContext,
		nint fence,
		SafeFileHandle? sharedFenceHandle,
		IDirect3DDevice winrtDevice,
		ContainerVisual rootVisual,
		ContainerVisual webVisual,
		object visualTargetRcw,
		GraphicsCaptureItem item,
		Direct3D11CaptureFramePool pool,
		GraphicsCaptureSession captureSession,
		SizeInt32 poolSize )
	{
		_gpuSession = gpuSession;
		_postToUi = postToUi;
		_d3dDevice = d3dDevice;
		_d3dContext = d3dContext;
		_fence = fence;
		_sharedFenceHandle = sharedFenceHandle;
		_winrtDevice = winrtDevice;
		_rootVisual = rootVisual;
		_webVisual = webVisual;
		_visualTargetRcw = visualTargetRcw;
		_item = item;
		_pool = pool;
		_captureSession = captureSession;
		_poolSize = poolSize;
		_pool.FrameArrived += OnFrameArrived;
		_captureSession.StartCapture();
	}

	/// <summary>Gets the Goo zero-copy GPU surface session displaying captured WebView2 frames.</summary>
	internal GpuSurfaceSession Session => _gpuSession;

	/// <summary>Gets the COM visual target object bound to <c>CoreWebView2CompositionController.RootVisualTarget</c>.</summary>
	internal object VisualTarget => _visualTargetRcw;

	/// <summary>Opens a WebView2 offscreen GPU capture bridge for <paramref name="window"/>, or returns null when unsupported.</summary>
	internal static WebView2GpuBridge? TryOpen( Window window, Action<Action> postToUi )
	{
		if ( !GraphicsCaptureSession.IsSupported() )
			return null;

		var gpuSession = GpuSurfaceSession.Open( window );
		if ( gpuSession is null )
			return null;

		if ( !gpuSession.QueryFormat( GpuTextureHandleKind.D3D11TextureNt, VkFormatB8G8R8A8Unorm ).IsSupported )
		{
			gpuSession.Dispose();
			return null;
		}

		nint d3dDevice = 0;
		nint d3dContext = 0;
		nint fence = 0;
		SafeFileHandle? sharedFenceHandle = null;
		IDirect3DDevice? winrtDevice = null;
		ContainerVisual? rootVisual = null;
		ContainerVisual? webVisual = null;
		object? visualTargetRcw = null;
		Direct3D11CaptureFramePool? pool = null;
		GraphicsCaptureSession? captureSession = null;
		try
		{
			var compositor = EnsureCompositor();
			var matchLuid = gpuSession.AdapterLuid.Length == 8 ? MemoryMarshal.Read<ulong>( gpuSession.AdapterLuid.Span ) : 0UL;
			CreateD3d11( matchLuid, out d3dDevice, out d3dContext, out winrtDevice );
			TryCreateSharedFence( d3dDevice, out fence, out sharedFenceHandle );

			rootVisual = compositor.CreateContainerVisual();
			rootVisual.Size = new Vector2( InitialSize, InitialSize );
			webVisual = compositor.CreateContainerVisual();
			webVisual.RelativeSizeAdjustment = Vector2.One;
			rootVisual.Children.InsertAtTop( webVisual );

			var abi = MarshalInspectable<object>.FromManaged( webVisual );
			try
			{
				visualTargetRcw = Marshal.GetObjectForIUnknown( abi );
			}
			finally
			{
				Marshal.Release( abi );
			}

			var item = GraphicsCaptureItem.CreateFromVisual( rootVisual );
			var poolSize = new SizeInt32 { Width = InitialSize, Height = InitialSize };
			pool = Direct3D11CaptureFramePool.CreateFreeThreaded( winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, poolSize );
			captureSession = pool.CreateCaptureSession( item );
			captureSession.IsCursorCaptureEnabled = false;
			return new WebView2GpuBridge(
				gpuSession, postToUi, d3dDevice, d3dContext, fence, sharedFenceHandle,
				winrtDevice, rootVisual, webVisual, visualTargetRcw, item, pool, captureSession, poolSize );
		}
		catch ( Exception )
		{
			captureSession?.Dispose();
			pool?.Dispose();
			if ( visualTargetRcw is not null && Marshal.IsComObject( visualTargetRcw ) )
				Marshal.ReleaseComObject( visualTargetRcw );
			webVisual?.Dispose();
			rootVisual?.Dispose();
			winrtDevice?.Dispose();
			sharedFenceHandle?.Dispose();
			ReleaseCom( ref fence );
			ReleaseCom( ref d3dContext );
			ReleaseCom( ref d3dDevice );
			gpuSession.Dispose();
			return null;
		}
	}

	/// <summary>Updates the offscreen visual and capture pool dimensions in physical pixels.</summary>
	internal void Resize( int width, int height )
	{
		if ( _disposed )
			return;

		var w = Math.Max( 1, width );
		var h = Math.Max( 1, height );
		if ( w == _targetWidth && h == _targetHeight )
			return;

		_targetWidth = w;
		_targetHeight = h;
		_rootVisual.Size = new Vector2( w, h );
		_poolSize = new SizeInt32 { Width = w, Height = h };
		_pool.Recreate( _winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize );
	}

	/// <summary>Releases capture, D3D11, WinRT visual, and Goo GPU surface resources.</summary>
	public void Dispose()
	{
		if ( _disposed )
			return;

		_disposed = true;
		_pool.FrameArrived -= OnFrameArrived;
		_captureSession.Dispose();
		_pool.Dispose();
		DisposeRing();
		_gpuSession.Dispose();
		if ( Marshal.IsComObject( _visualTargetRcw ) )
			Marshal.ReleaseComObject( _visualTargetRcw );
		_webVisual.Dispose();
		_rootVisual.Dispose();
		_winrtDevice.Dispose();
		_sharedFenceHandle?.Dispose();
		_sharedFenceHandle = null;
		ReleaseCom( ref _fence );
		ReleaseCom( ref _d3dContext );
		ReleaseCom( ref _d3dDevice );
		GC.KeepAlive( _item );
	}

	/// <summary>Queues a UI-thread frame pump when a new captured frame arrives.</summary>
	private void OnFrameArrived( Direct3D11CaptureFramePool sender, object args )
	{
		if ( _disposed )
			return;
		if ( Interlocked.CompareExchange( ref _pumpQueued, 1, 0 ) == 0 )
			_postToUi( PumpFrames );
	}

	/// <summary>Copies the latest captured frame into a shared D3D11 texture and publishes it to Goo.</summary>
	private void PumpFrames()
	{
		Interlocked.Exchange( ref _pumpQueued, 0 );
		if ( _disposed || _gpuSession.IsDeviceLost )
			return;

		Direct3D11CaptureFrame? frame = null;
		while ( _pool.TryGetNextFrame() is { } newer )
		{
			frame?.Dispose();
			frame = newer;
		}
		if ( frame is null )
			return;

		using ( frame )
		{
			var content = frame.ContentSize;
			if ( content.Width < 1 || content.Height < 1 )
				return;

			if ( (content.Width != _poolSize.Width || content.Height != _poolSize.Height)
				&& content.Width == _targetWidth && content.Height == _targetHeight )
			{
				_poolSize = content;
				_pool.Recreate( _winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize );
			}

			var srcTex = ExtractTexture2D( frame.Surface );
			if ( srcTex == 0 )
				return;

			try
			{
				D3d11Texture2DDesc srcDesc;
				((delegate* unmanaged[Stdcall]<nint, D3d11Texture2DDesc*, void>)( *(nint**)srcTex )[10])( srcTex, &srcDesc );
				var copyW = Math.Clamp( content.Width, 1, (int)srcDesc.Width );
				var copyH = Math.Clamp( content.Height, 1, (int)srcDesc.Height );
				if ( !EnsureRing( copyW, copyH ) )
					return;

				var slot = AcquireFreeSlot();
				if ( slot is null )
					return;

				var box = new D3d11Box { Left = 0, Top = 0, Front = 0, Right = (uint)copyW, Bottom = (uint)copyH, Back = 1 };
				((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, D3d11Box*, void>)( *(nint**)_d3dContext )[46])(
					_d3dContext, slot.D3dTexture, 0, 0, 0, 0, srcTex, 0, &box );

				var useFence = false;
				ulong signaledValue = 0;
				if ( _fence != 0 && _sharedFenceHandle is { IsInvalid: false } )
				{
					signaledValue = ++_fenceValue;
					var hr = ((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)( *(nint**)_d3dContext )[147])( _d3dContext, _fence, signaledValue );
					useFence = hr >= 0;
				}
				((delegate* unmanaged[Stdcall]<nint, void>)( *(nint**)_d3dContext )[111])( _d3dContext );

				var frameDesc = new GpuSurfaceFrame { Width = copyW, Height = copyH, AlphaMode = GpuSurfaceAlphaMode.Premultiplied };
				Action<GpuSurfaceFrameRelease> onRelease = rel =>
				{
					rel.ReleaseSync?.Dispose();
					slot.Release();
				};
				var published = false;
				if ( useFence && _sharedFenceHandle is not null )
				{
					var sync = new GpuSurfaceSync
					{
						Kind = GpuSurfaceSyncKind.D3D12Fence,
						Handle = _sharedFenceHandle,
						Timeline = true,
						Value = (long)signaledValue,
						ImageLayout = VkImageLayoutGeneral,
						QueueFamily = VkQueueFamilyExternal,
					};
					published = _gpuSession.Publish( slot.GpuTexture, frameDesc, sync, onRelease );
				}
				if ( !published )
				{
					published = _gpuSession.Publish( slot.GpuTexture, frameDesc, GpuSurfaceSync.AlreadyComplete( VkImageLayoutGeneral ), onRelease );
				}
				if ( !published )
					slot.Release();
			}
			finally
			{
				Marshal.Release( srcTex );
			}
		}
	}

	/// <summary>Ensures the shared texture ring exists and matches the given pixel dimensions.</summary>
	private bool EnsureRing( int width, int height )
	{
		if ( _ringWidth == width && _ringHeight == height && _ring[0] is not null )
			return true;

		DisposeRing();
		_ringWidth = width;
		_ringHeight = height;
		var desc = new D3d11Texture2DDesc
		{
			Width = (uint)width,
			Height = (uint)height,
			MipLevels = 1,
			ArraySize = 1,
			Format = DxgiFormatB8G8R8A8Unorm,
			SampleCount = 1,
			SampleQuality = 0,
			Usage = 0,
			BindFlags = 0x28u, // SHADER_RESOURCE | RENDER_TARGET
			CpuAccessFlags = 0,
			MiscFlags = 0x802u, // SHARED_NTHANDLE | SHARED
		};

		for ( var i = 0; i < RingCount; i++ )
		{
			nint tex = 0;
			nint resource = 0;
			nint ntHandle = 0;
			try
			{
				Marshal.ThrowExceptionForHR( ((delegate* unmanaged[Stdcall]<nint, D3d11Texture2DDesc*, nint, nint*, int>)( *(nint**)_d3dDevice )[5])( _d3dDevice, &desc, 0, &tex ) );
				Marshal.ThrowExceptionForHR( Marshal.QueryInterface( tex, in IidDxgiResource1, out resource ) );
				Marshal.ThrowExceptionForHR( ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, nint*, int>)( *(nint**)resource )[13])( resource, 0, 0x80000001u, 0, &ntHandle ) );
				using var safeHandle = new SafeFileHandle( ntHandle, ownsHandle: true );
				ntHandle = 0;
				var imported = _gpuSession.ImportVulkan( new GpuVulkanTextureDescription
				{
					HandleKind = GpuTextureHandleKind.D3D11TextureNt,
					Memory = safeHandle,
					Width = width,
					Height = height,
					Format = VkFormatB8G8R8A8Unorm,
					Tiling = 0,
					ImageUsage = VkImageUsageSampledBit,
					DedicatedAllocation = true,
				} );
				if ( imported is null )
				{
					Marshal.Release( tex );
					DisposeRing();
					return false;
				}
				_ring[i] = new RingSlot( tex, imported );
				tex = 0;
			}
			catch ( Exception )
			{
				if ( ntHandle != 0 )
					_ = CloseHandle( ntHandle );
				if ( tex != 0 )
					Marshal.Release( tex );
				DisposeRing();
				return false;
			}
			finally
			{
				if ( resource != 0 )
					Marshal.Release( resource );
			}
		}
		return true;
	}

	/// <summary>Atomically acquires an idle slot from the shared texture ring, or returns null.</summary>
	private RingSlot? AcquireFreeSlot()
	{
		for ( var i = 0; i < _ring.Length; i++ )
		{
			if ( _ring[i] is { } slot && slot.TryAcquire() )
				return slot;
		}
		return null;
	}

	/// <summary>Disposes every texture slot in the ring and clears its recorded dimensions.</summary>
	private void DisposeRing()
	{
		for ( var i = 0; i < _ring.Length; i++ )
		{
			if ( _ring[i] is { } slot )
			{
				_ring[i] = null;
				slot.Dispose();
			}
		}
		_ringWidth = 0;
		_ringHeight = 0;
	}

	/// <summary>Returns the UI thread's WinRT compositor, creating its dispatcher queue when needed.</summary>
	private static Compositor EnsureCompositor()
	{
		if ( DispatcherQueue.GetForCurrentThread() is null && s_dispatcherQueueController == 0 )
		{
			var options = new DispatcherQueueOptions { DwSize = Marshal.SizeOf<DispatcherQueueOptions>(), ThreadType = 2, ApartmentType = 0 };
			Marshal.ThrowExceptionForHR( CreateDispatcherQueueController( options, out s_dispatcherQueueController ) );
		}
		return s_compositor ??= new Compositor();
	}

	/// <summary>Creates a D3D11 device matching <paramref name="matchLuid"/> when possible and wraps it for WinRT.</summary>
	private static void CreateD3d11( ulong matchLuid, out nint device5, out nint context4, out IDirect3DDevice winrtDevice )
	{
		nint adapter = 0;
		nint rawDev = 0;
		nint rawCtx = 0;
		nint dxgiDev = 0;
		device5 = 0;
		context4 = 0;
		try
		{
			if ( matchLuid != 0 )
				adapter = FindAdapterByLuid( matchLuid );
			var driverType = adapter != 0 ? 0 : 1; // UNKNOWN when adapter is provided, else HARDWARE
			Marshal.ThrowExceptionForHR( D3D11CreateDevice( adapter, driverType, 0, 0x20u, 0, 0, 7u, out rawDev, out _, out rawCtx ) );
			Marshal.ThrowExceptionForHR( Marshal.QueryInterface( rawDev, in IidD3d11Device5, out device5 ) );
			Marshal.ThrowExceptionForHR( Marshal.QueryInterface( rawCtx, in IidD3d11Context4, out context4 ) );
			Marshal.ThrowExceptionForHR( Marshal.QueryInterface( rawDev, in IidDxgiDevice, out dxgiDev ) );
			Marshal.ThrowExceptionForHR( CreateDirect3D11DeviceFromDXGIDevice( dxgiDev, out var inspectable ) );
			try
			{
				winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi( inspectable );
			}
			finally
			{
				Marshal.Release( inspectable );
			}
		}
		catch
		{
			ReleaseCom( ref context4 );
			ReleaseCom( ref device5 );
			throw;
		}
		finally
		{
			if ( dxgiDev != 0 )
				Marshal.Release( dxgiDev );
			if ( rawCtx != 0 )
				Marshal.Release( rawCtx );
			if ( rawDev != 0 )
				Marshal.Release( rawDev );
			if ( adapter != 0 )
				Marshal.Release( adapter );
		}
	}

	/// <summary>Finds the DXGI adapter matching <paramref name="matchLuid"/>, or returns 0.</summary>
	private static nint FindAdapterByLuid( ulong matchLuid )
	{
		var id = IidDxgiFactory1;
		if ( CreateDXGIFactory1( ref id, out var factory ) < 0 || factory == 0 )
			return 0;

		try
		{
			var luidOff = nint.Size == 8 ? 296 : 284;
			var desc = stackalloc byte[312];
			for ( uint i = 0; i < 64; i++ )
			{
				nint cand = 0;
				var hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)( *(nint**)factory )[12])( factory, i, &cand );
				if ( hr < 0 || cand == 0 )
					break;
				if ( ((delegate* unmanaged[Stdcall]<nint, byte*, int>)( *(nint**)cand )[10])( cand, desc ) >= 0 )
				{
					var luid = (ulong)Marshal.ReadInt64( (nint)desc, luidOff );
					if ( luid == matchLuid )
						return cand;
				}
				Marshal.Release( cand );
			}
			return 0;
		}
		finally
		{
			Marshal.Release( factory );
		}
	}

	/// <summary>Creates a shared D3D11 timeline fence and NT handle when supported by the device.</summary>
	private static void TryCreateSharedFence( nint device5, out nint fence, out SafeFileHandle? sharedHandle )
	{
		fence = 0;
		sharedHandle = null;
		var iid = IidD3d11Fence;
		nint created = 0;
		if ( ((delegate* unmanaged[Stdcall]<nint, ulong, uint, Guid*, nint*, int>)( *(nint**)device5 )[68])( device5, 0UL, 2u, &iid, &created ) < 0 || created == 0 )
			return;

		nint rawHandle = 0;
		if ( ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, nint*, int>)( *(nint**)created )[7])( created, 0, 0x10000000u, 0, &rawHandle ) < 0 || rawHandle == 0 )
		{
			Marshal.Release( created );
			return;
		}
		fence = created;
		sharedHandle = new SafeFileHandle( rawHandle, ownsHandle: true );
	}

	/// <summary>Extracts the underlying <c>ID3D11Texture2D</c> pointer from a WinRT capture surface.</summary>
	private static nint ExtractTexture2D( IDirect3DSurface surface )
	{
		var unk = MarshalInterface<IDirect3DSurface>.FromManaged( surface );
		try
		{
			if ( Marshal.QueryInterface( unk, in IidDxgiInterfaceAccess, out var access ) < 0 || access == 0 )
				return 0;
			try
			{
				var iid = IidD3d11Texture2D;
				nint tex = 0;
				return ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)( *(nint**)access )[3])( access, &iid, &tex ) >= 0 ? tex : 0;
			}
			finally
			{
				Marshal.Release( access );
			}
		}
		finally
		{
			Marshal.Release( unk );
		}
	}

	/// <summary>Releases a non-zero COM interface pointer and clears the reference.</summary>
	private static void ReleaseCom( ref nint ptr )
	{
		if ( ptr != 0 )
		{
			Marshal.Release( ptr );
			ptr = 0;
		}
	}

	/// <summary>Pairs a shared D3D11 texture with its imported Goo Vulkan texture and tracks in-flight publication.</summary>
	private sealed class RingSlot( nint d3dTexture, GpuSurfaceTexture gpuTexture ) : IDisposable
	{
		/// <summary>Gets the native <c>ID3D11Texture2D</c> pointer.</summary>
		internal nint D3dTexture { get; private set; } = d3dTexture;

		/// <summary>Gets the imported Goo Vulkan texture handle.</summary>
		internal GpuSurfaceTexture GpuTexture { get; } = gpuTexture;

		/// <summary>Tracks whether this slot is currently held by Goo (0 idle, 1 in flight).</summary>
		private int _inFlight;

		/// <summary>Marks the slot in flight if idle.</summary>
		internal bool TryAcquire() => Interlocked.CompareExchange( ref _inFlight, 1, 0 ) == 0;

		/// <summary>Returns the slot to the idle pool.</summary>
		internal void Release() => Interlocked.Exchange( ref _inFlight, 0 );

		/// <summary>Disposes the imported Vulkan texture and releases the D3D11 texture.</summary>
		public void Dispose()
		{
			GpuTexture.Dispose();
			if ( D3dTexture != 0 )
			{
				Marshal.Release( D3dTexture );
				D3dTexture = 0;
			}
		}
	}

	/// <summary>Native options struct for <see cref="CreateDispatcherQueueController"/>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct DispatcherQueueOptions
	{
		/// <summary>Size of this structure in bytes.</summary>
		public int DwSize;

		/// <summary>Dispatcher thread type.</summary>
		public int ThreadType;

		/// <summary>COM apartment type for the dispatcher thread.</summary>
		public int ApartmentType;
	}

	/// <summary>Native D3D11 2D texture descriptor.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct D3d11Texture2DDesc
	{
		/// <summary>Texture width in pixels.</summary>
		public uint Width;

		/// <summary>Texture height in pixels.</summary>
		public uint Height;

		/// <summary>Mipmap level count.</summary>
		public uint MipLevels;

		/// <summary>Texture array slice count.</summary>
		public uint ArraySize;

		/// <summary>DXGI pixel format.</summary>
		public int Format;

		/// <summary>Multisample count.</summary>
		public uint SampleCount;

		/// <summary>Multisample quality level.</summary>
		public uint SampleQuality;

		/// <summary>D3D11 usage flags.</summary>
		public int Usage;

		/// <summary>D3D11 bind flags.</summary>
		public uint BindFlags;

		/// <summary>D3D11 CPU access flags.</summary>
		public uint CpuAccessFlags;

		/// <summary>D3D11 miscellaneous resource flags.</summary>
		public uint MiscFlags;
	}

	/// <summary>Native D3D11 source region box for <c>CopySubresourceRegion</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct D3d11Box
	{
		/// <summary>Left pixel boundary.</summary>
		public uint Left;

		/// <summary>Top pixel boundary.</summary>
		public uint Top;

		/// <summary>Front depth boundary.</summary>
		public uint Front;

		/// <summary>Exclusive right pixel boundary.</summary>
		public uint Right;

		/// <summary>Exclusive bottom pixel boundary.</summary>
		public uint Bottom;

		/// <summary>Exclusive back depth boundary.</summary>
		public uint Back;
	}

	/// <summary>Creates a WinRT dispatcher queue controller on the current thread.</summary>
	[DllImport( "CoreMessaging.dll" )]
	private static extern int CreateDispatcherQueueController( DispatcherQueueOptions options, out nint dispatcherQueueController );

	/// <summary>Creates a DXGI 1.1 factory.</summary>
	[DllImport( "dxgi.dll" )]
	private static extern int CreateDXGIFactory1( ref Guid riid, out nint factory );

	/// <summary>Creates a D3D11 device and immediate context.</summary>
	[DllImport( "d3d11.dll" )]
	private static extern int D3D11CreateDevice( nint adapter, int driverType, nint software, uint flags, nint featureLevels, uint featureLevelCount, uint sdkVersion, out nint device, out int featureLevel, out nint context );

	/// <summary>Wraps a DXGI device as a WinRT Direct3D device.</summary>
	[DllImport( "d3d11.dll" )]
	private static extern int CreateDirect3D11DeviceFromDXGIDevice( nint dxgiDevice, out nint graphicsDevice );

	/// <summary>Closes a native Win32 handle.</summary>
	[DllImport( "kernel32.dll" )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static extern bool CloseHandle( nint handle );
}

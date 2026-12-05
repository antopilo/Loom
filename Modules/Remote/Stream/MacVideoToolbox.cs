using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Lokn.Modules.Remote;

/// <summary>Encodes BGRA frames to H.264 with VideoToolbox, the Mac's hardware encoder when it has one, else Apple's software encoder.</summary>
/// <remarks>
/// Emits the stream <see cref="MediaFoundationH264Encoder"/> does: baseline profile, real time with no frame reordering (B-frames) and low-latency rate
/// control where macOS has it; each frame is encoded and flushed at once, so one input gives one picture. VideoToolbox gives length-prefixed (AVCC) units
/// with the parameter sets kept apart; this writes them as an Annex B byte stream with four-byte start codes, the SPS and PPS before each key frame.
/// The NV12 input has the same BT.601 limited-range colors as on Windows. Uses one thread at a time.
/// </remarks>
[SupportedOSPlatform( "macos" )]
internal sealed unsafe class VideoToolboxH264Encoder : H264Encoder
{
	/// <summary>Defines the Annex B start code written before each unit.</summary>
	private static readonly byte[] StartCode = [0, 0, 0, 1];

	/// <summary>Defines how many times a frame the rate control dropped is given again.</summary>
	private const int MaxAttempts = 3;

	/// <summary>Stores the compression session.</summary>
	private readonly nint _session;

	/// <summary>Stores the frame rate, the time scale of the sample times.</summary>
	private readonly int _fps;

	/// <summary>Stores the encoded samples the session gave, retained, until <see cref="Encode"/> writes them; guarded by itself.</summary>
	private readonly List<nint> _samples = [];

	/// <summary>Stores the handle the session's callback finds this encoder by.</summary>
	private GCHandle _self;

	/// <summary>Stores the error the session's callback reported, or 0; guarded by <see cref="_samples"/>.</summary>
	private int _status;

	/// <summary>Counts the frames encoded, the next sample time in frames.</summary>
	private long _index;

	/// <summary>Creates an encoder for frames of one size.</summary>
	/// <exception cref="NotSupportedException">VideoToolbox is missing or no H.264 encoder accepts these settings.</exception>
	public VideoToolboxH264Encoder( int width, int height, int fps, int bitrate ) : base( width, height )
	{
		if ( !VideoToolbox.IsAvailable )
			throw new NotSupportedException( "VideoToolbox is not available." );

		_fps = Math.Max( fps, 1 );
		_self = GCHandle.Alloc( this );
		var keys = VideoToolbox.Names.Value;
		// Low-latency rate control (macOS 11.3) gives each frame at once at a steady size, and encodes a flushed frame faster than the hardware encoder,
		// which stays the fallback.
		foreach ( var isLowLatency in keys.LowLatency == 0 ? [false] : new[] { true, false } )
		{
			var session = CreateSession( keys, isLowLatency, bitrate );
			if ( session == 0 )
				continue;

			_session = session;
			return;
		}

		_self.Free();
		throw new NotSupportedException( "No H.264 encoder accepts this stream." );
	}

	/// <summary>Encodes one frame; returns its Annex B bytes, empty only when the encoder dropped it <see cref="MaxAttempts"/> times.</summary>
	/// <remarks>Low-latency rate control drops a frame that would overrun its budget; the same picture then goes again one frame time later, since
	/// <see cref="CaptureSession"/> skips an unchanged capture and would otherwise leave the viewer on an older picture.</remarks>
	/// <exception cref="NotSupportedException">VideoToolbox failed.</exception>
	public override byte[] Encode( BgraFrame frame )
	{
		nint buffer;
		VideoToolbox.Check( VideoToolbox.PixelBufferPoolCreatePixelBuffer( 0, VideoToolbox.CompressionSessionGetPixelBufferPool( _session ), &buffer ), "create a frame buffer" );
		try
		{
			Fill( frame, buffer );
			for ( var attempt = 0; attempt < MaxAttempts; attempt++ )
			{
				var time = new MediaTime( _index++, _fps );
				VideoToolbox.Check( VideoToolbox.CompressionSessionEncodeFrame( _session, buffer, time, new MediaTime( 1, _fps ), 0, 0, null ), "encode a frame" );
				VideoToolbox.Check( VideoToolbox.CompressionSessionCompleteFrames( _session, time ), "finish a frame" );
				var output = TakeOutput();
				if ( output.Length > 0 )
					return output;
			}

			return [];
		}
		finally
		{
			VideoToolbox.Release( buffer );
		}
	}

	/// <summary>Writes the samples the session gave as Annex B and lets go of them.</summary>
	/// <exception cref="NotSupportedException">The session reported an error.</exception>
	private byte[] TakeOutput()
	{
		lock ( _samples )
		{
			try
			{
				VideoToolbox.Check( _status, "encode a frame" );
				if ( _samples.Count == 0 )
					return [];

				using var output = new MemoryStream();
				foreach ( var sample in _samples )
					WriteAnnexB( sample, output );
				return output.ToArray();
			}
			finally
			{
				foreach ( var sample in _samples )
					VideoToolbox.Release( sample );
				_samples.Clear();
				_status = 0;
			}
		}
	}

	/// <summary>Releases the session.</summary>
	public override void Dispose()
	{
		VideoToolbox.CompressionSessionInvalidate( _session );
		VideoToolbox.Release( _session );
		lock ( _samples )
		{
			foreach ( var sample in _samples )
				VideoToolbox.Release( sample );
			_samples.Clear();
		}

		_self.Free();
	}

	/// <summary>Creates and configures a session; 0 when VideoToolbox refuses the settings.</summary>
	private nint CreateSession( VideoToolbox.Keys keys, bool isLowLatency, int bitrate )
	{
		var specification = isLowLatency
			? VideoToolbox.CreateDictionary( (keys.EnableHardware, keys.True), (keys.LowLatency, keys.True) )
			: VideoToolbox.CreateDictionary( (keys.EnableHardware, keys.True) );
		var format = VideoToolbox.CreateNumber( VideoToolbox.Nv12VideoRange );
		var width = VideoToolbox.CreateNumber( Width );
		var height = VideoToolbox.CreateNumber( Height );
		var surface = VideoToolbox.CreateDictionary();
		var attributes = VideoToolbox.CreateDictionary( (keys.PixelFormat, format), (keys.Width, width), (keys.Height, height), (keys.SurfaceProperties, surface) );
		var rate = VideoToolbox.CreateNumber( bitrate );
		var fps = VideoToolbox.CreateNumber( _fps );
		nint session = 0;
		try
		{
			if ( VideoToolbox.CompressionSessionCreate( 0, Width, Height, VideoToolbox.H264Codec, specification, attributes, 0, &OnEncoded, GCHandle.ToIntPtr( _self ), &session ) != 0 || session == 0 )
				return 0;

			// The frame rate only guides the rate control, and the matrix only labels the colors for other decoders.
			_ = VideoToolbox.SessionSetProperty( session, keys.ExpectedFrameRate, fps );
			_ = VideoToolbox.SessionSetProperty( session, keys.Matrix, keys.Matrix601 );
			if ( VideoToolbox.SessionSetProperty( session, keys.RealTime, keys.True ) == 0
				&& VideoToolbox.SessionSetProperty( session, keys.AllowFrameReordering, keys.False ) == 0
				&& SetProfile( session, keys )
				&& VideoToolbox.SessionSetProperty( session, keys.AverageBitRate, rate ) == 0
				&& VideoToolbox.CompressionSessionPrepareToEncodeFrames( session ) == 0 )
			{
				var created = session;
				session = 0;
				return created;
			}

			return 0;
		}
		finally
		{
			if ( session != 0 )
			{
				VideoToolbox.CompressionSessionInvalidate( session );
				VideoToolbox.Release( session );
			}

			foreach ( var value in (ReadOnlySpan<nint>)[specification, format, width, height, surface, attributes, rate, fps] )
				VideoToolbox.Release( value );
		}
	}

	/// <summary>Asks for the constrained baseline profile, the one Media Foundation's baseline encoders write, else baseline; false when the session takes neither.</summary>
	private static bool SetProfile( nint session, VideoToolbox.Keys keys ) =>
		(keys.ConstrainedBaseline != 0 && VideoToolbox.SessionSetProperty( session, keys.ProfileLevel, keys.ConstrainedBaseline ) == 0)
		|| VideoToolbox.SessionSetProperty( session, keys.ProfileLevel, keys.Baseline ) == 0;

	/// <summary>Writes the frame as NV12 into a pixel buffer of the encoded size.</summary>
	private void Fill( BgraFrame frame, nint buffer )
	{
		VideoToolbox.Check( VideoToolbox.PixelBufferLockBaseAddress( buffer, 0 ), "write a frame buffer" );
		try
		{
			var lumaStride = (int)VideoToolbox.PixelBufferGetBytesPerRowOfPlane( buffer, 0 );
			var chromaStride = (int)VideoToolbox.PixelBufferGetBytesPerRowOfPlane( buffer, 1 );
			var luma = new Span<byte>( VideoToolbox.PixelBufferGetBaseAddressOfPlane( buffer, 0 ), lumaStride * Height );
			var chroma = new Span<byte>( VideoToolbox.PixelBufferGetBaseAddressOfPlane( buffer, 1 ), chromaStride * (Height / 2) );
			ConvertToNv12( frame, luma, lumaStride, chroma, chromaStride, Width, Height );
		}
		finally
		{
			_ = VideoToolbox.PixelBufferUnlockBaseAddress( buffer, 0 );
		}
	}

	/// <summary>Writes one encoded sample as Annex B: the parameter sets first when it is a key frame, then each of its units after a start code.</summary>
	private static void WriteAnnexB( nint sample, MemoryStream output )
	{
		var format = VideoToolbox.SampleBufferGetFormatDescription( sample );
		nuint count;
		int headerLength;
		VideoToolbox.Check( VideoToolbox.GetH264ParameterSetAtIndex( format, 0, null, null, &count, &headerLength ), "read the parameter sets" );
		if ( IsKeyFrame( sample ) )
		{
			for ( nuint index = 0; index < count; index++ )
			{
				byte* set;
				nuint size;
				VideoToolbox.Check( VideoToolbox.GetH264ParameterSetAtIndex( format, index, &set, &size, null, null ), "read the parameter sets" );
				output.Write( StartCode );
				output.Write( new ReadOnlySpan<byte>( set, (int)size ) );
			}
		}

		var block = VideoToolbox.SampleBufferGetDataBuffer( sample );
		nuint contiguous, total;
		byte* data;
		VideoToolbox.Check( VideoToolbox.BlockBufferGetDataPointer( block, 0, &contiguous, &total, &data ), "read a frame" );
		if ( contiguous == total )
		{
			WriteUnits( new ReadOnlySpan<byte>( data, (int)total ), headerLength, output );
			return;
		}

		var copy = new byte[(int)total];
		fixed ( byte* target = copy )
			VideoToolbox.Check( VideoToolbox.BlockBufferCopyDataBytes( block, 0, total, target ), "read a frame" );
		WriteUnits( copy, headerLength, output );
	}

	/// <summary>Rewrites length-prefixed units as start-code-prefixed ones.</summary>
	/// <exception cref="NotSupportedException">A length runs past the sample.</exception>
	private static void WriteUnits( ReadOnlySpan<byte> units, int headerLength, MemoryStream output )
	{
		var offset = 0;
		while ( offset + headerLength <= units.Length )
		{
			var length = 0;
			for ( var index = 0; index < headerLength; index++ )
				length = (length << 8) | units[offset + index];
			offset += headerLength;
			if ( length <= 0 || length > units.Length - offset )
				throw new NotSupportedException( "VideoToolbox gave a malformed frame." );

			output.Write( StartCode );
			output.Write( units.Slice( offset, length ) );
			offset += length;
		}
	}

	/// <summary>Reports whether a sample is a key frame: one without the not-sync attachment.</summary>
	private static bool IsKeyFrame( nint sample )
	{
		var attachments = VideoToolbox.SampleBufferGetSampleAttachmentsArray( sample, false );
		if ( attachments == 0 || VideoToolbox.ArrayGetCount( attachments ) == 0 )
			return true;

		var notSync = VideoToolbox.DictionaryGetValue( VideoToolbox.ArrayGetValueAtIndex( attachments, 0 ), VideoToolbox.Names.Value.NotSync );
		return notSync == 0 || !VideoToolbox.BooleanGetValue( notSync );
	}

	/// <summary>Receives an encoded sample from the session, during <see cref="VideoToolbox.CompressionSessionCompleteFrames"/> at the latest, and keeps it retained.</summary>
	[UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
	private static void OnEncoded( nint encoder, nint frame, int status, uint flags, nint sample )
	{
		var self = (VideoToolboxH264Encoder)GCHandle.FromIntPtr( encoder ).Target!;
		lock ( self._samples )
		{
			if ( status != 0 )
				self._status = status;
			else if ( sample != 0 )
				self._samples.Add( VideoToolbox.Retain( sample ) );
		}
	}
}

/// <summary>Decodes an H.264 Annex B stream, from either host's encoder, to RGBA images with VideoToolbox.</summary>
/// <remarks>
/// VideoToolbox takes length-prefixed (AVCC) units and the parameter sets as a format description, so each frame's SPS and PPS make a new session when
/// they change, and its other units are rewritten with four-byte lengths; access unit delimiters and filler are left out. Decoding is synchronous and the
/// NV12 picture is converted with the same BT.601 limited-range math as on Windows. Feed every frame of a stream in order. Uses one thread at a time.
/// </remarks>
[SupportedOSPlatform( "macos" )]
internal sealed unsafe class VideoToolboxH264Decoder : H264Decoder
{
	/// <summary>Defines the Annex B start code searched for.</summary>
	private static readonly byte[] StartCode = [0, 0, 1];

	/// <summary>Stores the handle the session's callback finds this decoder by.</summary>
	private GCHandle _self;

	/// <summary>Stores the decompression session, or 0 before the first parameter sets.</summary>
	private nint _session;

	/// <summary>Stores the format description made from the parameter sets, or 0.</summary>
	private nint _format;

	/// <summary>Stores the sequence parameter set the session decodes with.</summary>
	private byte[] _sps = [];

	/// <summary>Stores the picture parameter set the session decodes with.</summary>
	private byte[] _pps = [];

	/// <summary>Stores the picture the callback gave, retained, or 0.</summary>
	private nint _image;

	/// <summary>Stores the error the callback reported, or 0.</summary>
	private int _status;

	/// <summary>Counts the frames decoded, the next sample time.</summary>
	private long _index;

	/// <summary>Creates a decoder; its session starts with the stream's first parameter sets.</summary>
	/// <exception cref="NotSupportedException">VideoToolbox is missing.</exception>
	public VideoToolboxH264Decoder()
	{
		if ( !VideoToolbox.IsAvailable )
			throw new NotSupportedException( "VideoToolbox is not available." );

		_self = GCHandle.Alloc( this );
	}

	/// <inheritdoc/>
	/// <exception cref="NotSupportedException">VideoToolbox refused the parameter sets or the frame.</exception>
	public override BgraFrame? Decode( byte[] data, int width, int height )
	{
		ReadOnlySpan<byte> sps = default, pps = default;
		var size = 0;
		var position = 0;
		while ( NextUnit( data, ref position, out var unit ) )
		{
			switch ( data[unit.Start] & 0x1F )
			{
				case 7:
					sps = data.AsSpan( unit );
					break;
				case 8:
					pps = data.AsSpan( unit );
					break;
				case 9 or 12:
					break;
				default:
					size += 4 + unit.GetOffsetAndLength( data.Length ).Length;
					break;
			}
		}

		if ( (!sps.IsEmpty && !sps.SequenceEqual( _sps )) || (!pps.IsEmpty && !pps.SequenceEqual( _pps )) || _session == 0 )
			Start( sps.IsEmpty ? _sps : sps.ToArray(), pps.IsEmpty ? _pps : pps.ToArray() );
		if ( _session == 0 || size == 0 )
			return null;

		var sample = CreateSample( data, size );
		try
		{
			uint flags;
			VideoToolbox.Check( VideoToolbox.DecompressionSessionDecodeFrame( _session, sample, 0, 0, &flags ), "decode a frame" );
			_ = VideoToolbox.DecompressionSessionWaitForAsynchronousFrames( _session );
		}
		finally
		{
			VideoToolbox.Release( sample );
		}

		var image = _image;
		var status = _status;
		_image = 0;
		_status = 0;
		try
		{
			VideoToolbox.Check( status, "decode a frame" );
			return image == 0 ? null : ConvertImage( image, width, height );
		}
		finally
		{
			VideoToolbox.Release( image );
		}
	}

	/// <summary>Releases the session.</summary>
	public override void Dispose()
	{
		Stop();
		_self.Free();
	}

	/// <summary>Makes a session for new parameter sets; leaves none while either set is still missing.</summary>
	/// <exception cref="NotSupportedException">VideoToolbox refused the parameter sets.</exception>
	private void Start( byte[] sps, byte[] pps )
	{
		Stop();
		_sps = sps;
		_pps = pps;
		if ( sps.Length == 0 || pps.Length == 0 )
			return;

		fixed ( byte* spsData = sps, ppsData = pps )
		{
			var sets = stackalloc byte*[] { spsData, ppsData };
			var sizes = stackalloc nuint[] { (nuint)sps.Length, (nuint)pps.Length };
			nint format;
			VideoToolbox.Check( VideoToolbox.FormatDescriptionCreateFromH264ParameterSets( 0, 2, sets, sizes, 4, &format ), "read the parameter sets" );
			_format = format;
		}

		var keys = VideoToolbox.Names.Value;
		var pixelFormat = VideoToolbox.CreateNumber( VideoToolbox.Nv12VideoRange );
		var attributes = VideoToolbox.CreateDictionary( (keys.PixelFormat, pixelFormat) );
		try
		{
			var callback = new VideoToolbox.DecodeCallback { Callback = &OnDecoded, Context = GCHandle.ToIntPtr( _self ) };
			nint session;
			VideoToolbox.Check( VideoToolbox.DecompressionSessionCreate( 0, _format, 0, attributes, &callback, &session ), "start decoding" );
			_session = session;
			_ = VideoToolbox.SessionSetProperty( session, keys.DecodeRealTime, keys.True );
		}
		finally
		{
			VideoToolbox.Release( attributes );
			VideoToolbox.Release( pixelFormat );
		}
	}

	/// <summary>Ends the session and drops the format description.</summary>
	private void Stop()
	{
		if ( _session != 0 )
		{
			VideoToolbox.DecompressionSessionInvalidate( _session );
			VideoToolbox.Release( _session );
			_session = 0;
		}

		VideoToolbox.Release( _format );
		_format = 0;
	}

	/// <summary>Wraps the frame's units other than parameter sets, delimiters and filler as one AVCC sample with four-byte lengths.</summary>
	private nint CreateSample( byte[] data, int size )
	{
		nint block;
		VideoToolbox.Check( VideoToolbox.BlockBufferCreateWithMemoryBlock( 0, null, (nuint)size, 0, null, 0, (nuint)size, VideoToolbox.AssureMemoryNow, &block ), "copy a frame" );
		try
		{
			byte* target;
			VideoToolbox.Check( VideoToolbox.BlockBufferGetDataPointer( block, 0, null, null, &target ), "copy a frame" );
			var output = new Span<byte>( target, size );
			var position = 0;
			while ( NextUnit( data, ref position, out var unit ) )
			{
				if ( (data[unit.Start] & 0x1F) is 7 or 8 or 9 or 12 )
					continue;

				var source = data.AsSpan( unit );
				System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian( output, source.Length );
				source.CopyTo( output[4..] );
				output = output[(4 + source.Length)..];
			}

			var timing = new VideoToolbox.SampleTiming { Duration = MediaTime.Invalid, Presentation = new( _index++, 30 ), Decode = MediaTime.Invalid };
			var sampleSize = (nuint)size;
			nint sample;
			VideoToolbox.Check( VideoToolbox.SampleBufferCreateReady( 0, block, _format, 1, 1, &timing, 1, &sampleSize, &sample ), "copy a frame" );
			return sample;
		}
		finally
		{
			VideoToolbox.Release( block );
		}
	}

	/// <summary>Converts the decoded NV12 picture to RGBA of at most the frame's size.</summary>
	/// <exception cref="NotSupportedException">The picture is not NV12.</exception>
	private static BgraFrame ConvertImage( nint image, int width, int height )
	{
		if ( VideoToolbox.PixelBufferGetPixelFormatType( image ) is not (VideoToolbox.Nv12VideoRange or VideoToolbox.Nv12FullRange) )
			throw new NotSupportedException( "VideoToolbox gave a picture that is not NV12." );

		VideoToolbox.Check( VideoToolbox.PixelBufferLockBaseAddress( image, VideoToolbox.ReadOnly ), "read a picture" );
		try
		{
			width = Math.Min( width, (int)VideoToolbox.PixelBufferGetWidth( image ) );
			height = Math.Min( height, (int)VideoToolbox.PixelBufferGetHeight( image ) );
			var lumaStride = (int)VideoToolbox.PixelBufferGetBytesPerRowOfPlane( image, 0 );
			var chromaStride = (int)VideoToolbox.PixelBufferGetBytesPerRowOfPlane( image, 1 );
			var luma = new ReadOnlySpan<byte>( VideoToolbox.PixelBufferGetBaseAddressOfPlane( image, 0 ), lumaStride * (int)VideoToolbox.PixelBufferGetHeightOfPlane( image, 0 ) );
			var chroma = new ReadOnlySpan<byte>( VideoToolbox.PixelBufferGetBaseAddressOfPlane( image, 1 ), chromaStride * (int)VideoToolbox.PixelBufferGetHeightOfPlane( image, 1 ) );
			return ConvertToRgba( luma, lumaStride, chroma, chromaStride, width, height );
		}
		finally
		{
			_ = VideoToolbox.PixelBufferUnlockBaseAddress( image, VideoToolbox.ReadOnly );
		}
	}

	/// <summary>Finds the next Annex B unit at or after a position, without its start code or trailing zero bytes; false when none is left.</summary>
	private static bool NextUnit( byte[] data, ref int position, out Range unit )
	{
		unit = default;
		while ( true )
		{
			var found = data.AsSpan( position ).IndexOf( StartCode );
			if ( found < 0 )
			{
				position = data.Length;
				return false;
			}

			var start = position + found + StartCode.Length;
			var next = data.AsSpan( start ).IndexOf( StartCode );
			var end = next < 0 ? data.Length : start + next;
			position = end;
			while ( end > start && data[end - 1] == 0 )
				end--;
			if ( end > start )
			{
				unit = start..end;
				return true;
			}
		}
	}

	/// <summary>Receives a decoded picture from the session, before <see cref="VideoToolbox.DecompressionSessionDecodeFrame"/> returns, and keeps it retained.</summary>
	[UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
	private static void OnDecoded( nint decoder, nint frame, int status, uint flags, nint image, MediaTime presentation, MediaTime duration )
	{
		var self = (VideoToolboxH264Decoder)GCHandle.FromIntPtr( decoder ).Target!;
		if ( status != 0 )
		{
			self._status = status;
			return;
		}

		if ( image == 0 )
			return;

		VideoToolbox.Release( self._image );
		self._image = VideoToolbox.Retain( image );
	}
}

/// <summary>Mirrors <c>CMTime</c>: a time as a count of units of a time scale.</summary>
[StructLayout( LayoutKind.Sequential )]
internal struct MediaTime( long value, int scale )
{
	/// <summary>Defines <c>kCMTimeInvalid</c>.</summary>
	public static readonly MediaTime Invalid = default;

	/// <summary>The count.</summary>
	public long Value = value;

	/// <summary>The units per second.</summary>
	public int Scale = scale;

	/// <summary>The flags; <c>kCMTimeFlags_Valid</c> for a time made from a value.</summary>
	public uint Flags = 1;

	/// <summary>The epoch.</summary>
	public long Epoch;
}

/// <summary>Calls the few VideoToolbox, Core Media, Core Video and Core Foundation functions the H.264 stream needs on macOS.</summary>
/// <remarks>Every <c>nint</c> is a Core Foundation object the caller owns and releases with <see cref="Release"/>, unless a Get function returned it.</remarks>
[SupportedOSPlatform( "macos" )]
internal static unsafe class VideoToolbox
{
	/// <summary>Defines <c>kCMVideoCodecType_H264</c>, <c>'avc1'</c>.</summary>
	internal const uint H264Codec = 0x61766331;

	/// <summary>Defines <c>kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange</c>, <c>'420v'</c>: NV12 with limited-range luma.</summary>
	internal const uint Nv12VideoRange = 0x34323076;

	/// <summary>Defines <c>kCVPixelFormatType_420YpCbCr8BiPlanarFullRange</c>, <c>'420f'</c>.</summary>
	internal const uint Nv12FullRange = 0x34323066;

	/// <summary>Defines <c>kCVPixelBufferLock_ReadOnly</c>.</summary>
	internal const ulong ReadOnly = 1;

	/// <summary>Defines <c>kCMBlockBufferAssureMemoryNowFlag</c>.</summary>
	internal const uint AssureMemoryNow = 1;

	/// <summary>Defines Core Foundation.</summary>
	private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

	/// <summary>Defines Core Media.</summary>
	private const string CoreMedia = "/System/Library/Frameworks/CoreMedia.framework/CoreMedia";

	/// <summary>Defines Core Video.</summary>
	private const string CoreVideo = "/System/Library/Frameworks/CoreVideo.framework/CoreVideo";

	/// <summary>Defines VideoToolbox.</summary>
	private const string Toolbox = "/System/Library/Frameworks/VideoToolbox.framework/VideoToolbox";

	/// <summary>Defines <c>kCFNumberSInt32Type</c>.</summary>
	private const int Int32Number = 3;

	/// <summary>Holds whether VideoToolbox loads, read once.</summary>
	private static readonly Lazy<bool> Loads = new( () => NativeLibrary.TryLoad( Toolbox, out _ ) );

	/// <summary>Holds the exported keys and constants, read once.</summary>
	internal static readonly Lazy<Keys> Names = new( Keys.Load );

	/// <summary>Gets whether this Mac has VideoToolbox.</summary>
	internal static bool IsAvailable => Loads.Value;

	/// <summary>Throws when a call failed.</summary>
	/// <exception cref="NotSupportedException">The status is an error.</exception>
	internal static void Check( int status, string action )
	{
		if ( status != 0 )
			throw new NotSupportedException( $"VideoToolbox could not {action} (error {status})." );
	}

	/// <summary>Creates a dictionary of Core Foundation keys and values, which it retains.</summary>
	internal static nint CreateDictionary( params ReadOnlySpan<(nint Key, nint Value)> entries )
	{
		var keys = stackalloc nint[Math.Max( entries.Length, 1 )];
		var values = stackalloc nint[Math.Max( entries.Length, 1 )];
		for ( var index = 0; index < entries.Length; index++ )
		{
			keys[index] = entries[index].Key;
			values[index] = entries[index].Value;
		}

		var names = Names.Value;
		return DictionaryCreate( 0, keys, values, entries.Length, names.KeyCallbacks, names.ValueCallbacks );
	}

	/// <summary>Creates a 32-bit number.</summary>
	internal static nint CreateNumber( int value ) => NumberCreate( 0, Int32Number, &value );

	/// <summary>Creates a 32-bit number from a four-character code.</summary>
	internal static nint CreateNumber( uint value ) => CreateNumber( unchecked((int)value) );

	/// <summary>Releases a Core Foundation object, ignoring none.</summary>
	internal static void Release( nint value )
	{
		if ( value != 0 )
			CFRelease( value );
	}

	/// <summary>Holds the exported keys and constants the stream reads; a key this macOS lacks is 0.</summary>
	internal sealed record Keys( nint True, nint False, nint KeyCallbacks, nint ValueCallbacks, nint RealTime, nint AllowFrameReordering, nint ProfileLevel, nint AverageBitRate,
		nint ExpectedFrameRate, nint Baseline, nint ConstrainedBaseline, nint EnableHardware, nint LowLatency, nint DecodeRealTime, nint PixelFormat,
		nint Width, nint Height, nint SurfaceProperties, nint Matrix, nint Matrix601, nint NotSync )
	{
		/// <summary>Reads the keys from the frameworks.</summary>
		public static Keys Load()
		{
			var foundation = NativeLibrary.Load( CoreFoundation );
			var media = NativeLibrary.Load( CoreMedia );
			var video = NativeLibrary.Load( CoreVideo );
			var toolbox = NativeLibrary.Load( Toolbox );
			nint Read( nint library, string name ) => NativeLibrary.TryGetExport( library, name, out var address ) ? Marshal.ReadIntPtr( address ) : 0;
			return new( Read( foundation, "kCFBooleanTrue" ), Read( foundation, "kCFBooleanFalse" ),
				NativeLibrary.GetExport( foundation, "kCFTypeDictionaryKeyCallBacks" ), NativeLibrary.GetExport( foundation, "kCFTypeDictionaryValueCallBacks" ),
				Read( toolbox, "kVTCompressionPropertyKey_RealTime" ), Read( toolbox, "kVTCompressionPropertyKey_AllowFrameReordering" ),
				Read( toolbox, "kVTCompressionPropertyKey_ProfileLevel" ), Read( toolbox, "kVTCompressionPropertyKey_AverageBitRate" ),
				Read( toolbox, "kVTCompressionPropertyKey_ExpectedFrameRate" ),
				Read( toolbox, "kVTProfileLevel_H264_Baseline_AutoLevel" ), Read( toolbox, "kVTProfileLevel_H264_ConstrainedBaseline_AutoLevel" ),
				Read( toolbox, "kVTVideoEncoderSpecification_EnableHardwareAcceleratedVideoEncoder" ), Read( toolbox, "kVTVideoEncoderSpecification_EnableLowLatencyRateControl" ),
				Read( toolbox, "kVTDecompressionPropertyKey_RealTime" ), Read( video, "kCVPixelBufferPixelFormatTypeKey" ), Read( video, "kCVPixelBufferWidthKey" ),
				Read( video, "kCVPixelBufferHeightKey" ), Read( video, "kCVPixelBufferIOSurfacePropertiesKey" ), Read( toolbox, "kVTCompressionPropertyKey_YCbCrMatrix" ),
				Read( video, "kCVImageBufferYCbCrMatrix_ITU_R_601_4" ), Read( media, "kCMSampleAttachmentKey_NotSync" ) );
		}
	}

	/// <summary>Mirrors <c>CMSampleTimingInfo</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct SampleTiming
	{
		/// <summary>The sample's duration.</summary>
		public MediaTime Duration;

		/// <summary>The time the sample shows.</summary>
		public MediaTime Presentation;

		/// <summary>The time the sample decodes.</summary>
		public MediaTime Decode;
	}

	/// <summary>Mirrors <c>VTDecompressionOutputCallbackRecord</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct DecodeCallback
	{
		/// <summary>The function that receives each picture.</summary>
		public delegate* unmanaged[Cdecl]<nint, nint, int, uint, nint, MediaTime, MediaTime, void> Callback;

		/// <summary>The value passed to it first.</summary>
		public nint Context;
	}

	/// <summary>Creates a compression session.</summary>
	[DllImport( Toolbox, EntryPoint = "VTCompressionSessionCreate" )]
	internal static extern int CompressionSessionCreate( nint allocator, int width, int height, uint codec, nint encoderSpecification, nint sourceAttributes, nint dataAllocator,
		delegate* unmanaged[Cdecl]<nint, nint, int, uint, nint, void> callback, nint context, nint* session );

	/// <summary>Sets a session property.</summary>
	[DllImport( Toolbox, EntryPoint = "VTSessionSetProperty" )]
	internal static extern int SessionSetProperty( nint session, nint key, nint value );

	/// <summary>Readies a compression session's encoder.</summary>
	[DllImport( Toolbox, EntryPoint = "VTCompressionSessionPrepareToEncodeFrames" )]
	internal static extern int CompressionSessionPrepareToEncodeFrames( nint session );

	/// <summary>Gets the pool of input buffers a compression session prefers.</summary>
	[DllImport( Toolbox, EntryPoint = "VTCompressionSessionGetPixelBufferPool" )]
	internal static extern nint CompressionSessionGetPixelBufferPool( nint session );

	/// <summary>Submits a frame to a compression session.</summary>
	[DllImport( Toolbox, EntryPoint = "VTCompressionSessionEncodeFrame" )]
	internal static extern int CompressionSessionEncodeFrame( nint session, nint image, MediaTime presentation, MediaTime duration, nint properties, nint frameContext, uint* flags );

	/// <summary>Makes a compression session give every frame up to a time.</summary>
	[DllImport( Toolbox, EntryPoint = "VTCompressionSessionCompleteFrames" )]
	internal static extern int CompressionSessionCompleteFrames( nint session, MediaTime until );

	/// <summary>Ends a compression session.</summary>
	[DllImport( Toolbox, EntryPoint = "VTCompressionSessionInvalidate" )]
	internal static extern void CompressionSessionInvalidate( nint session );

	/// <summary>Creates a decompression session.</summary>
	[DllImport( Toolbox, EntryPoint = "VTDecompressionSessionCreate" )]
	internal static extern int DecompressionSessionCreate( nint allocator, nint format, nint decoderSpecification, nint imageAttributes, DecodeCallback* callback, nint* session );

	/// <summary>Decodes a sample.</summary>
	[DllImport( Toolbox, EntryPoint = "VTDecompressionSessionDecodeFrame" )]
	internal static extern int DecompressionSessionDecodeFrame( nint session, nint sample, uint flags, nint frameContext, uint* infoFlags );

	/// <summary>Waits for a decompression session's pending pictures.</summary>
	[DllImport( Toolbox, EntryPoint = "VTDecompressionSessionWaitForAsynchronousFrames" )]
	internal static extern int DecompressionSessionWaitForAsynchronousFrames( nint session );

	/// <summary>Ends a decompression session.</summary>
	[DllImport( Toolbox, EntryPoint = "VTDecompressionSessionInvalidate" )]
	internal static extern void DecompressionSessionInvalidate( nint session );

	/// <summary>Creates a format description from H.264 parameter sets.</summary>
	[DllImport( CoreMedia, EntryPoint = "CMVideoFormatDescriptionCreateFromH264ParameterSets" )]
	internal static extern int FormatDescriptionCreateFromH264ParameterSets( nint allocator, nuint count, byte** sets, nuint* sizes, int headerLength, nint* format );

	/// <summary>Reads an H.264 parameter set of a format description, their count and the unit length size.</summary>
	[DllImport( CoreMedia, EntryPoint = "CMVideoFormatDescriptionGetH264ParameterSetAtIndex" )]
	internal static extern int GetH264ParameterSetAtIndex( nint format, nuint index, byte** set, nuint* size, nuint* count, int* headerLength );

	/// <summary>Creates a block buffer.</summary>
	[DllImport( CoreMedia, EntryPoint = "CMBlockBufferCreateWithMemoryBlock" )]
	internal static extern int BlockBufferCreateWithMemoryBlock( nint allocator, void* memory, nuint blockLength, nint blockAllocator, void* customSource, nuint offset, nuint length, uint flags, nint* block );

	/// <summary>Points at a block buffer's bytes.</summary>
	[DllImport( CoreMedia, EntryPoint = "CMBlockBufferGetDataPointer" )]
	internal static extern int BlockBufferGetDataPointer( nint block, nuint offset, nuint* lengthAtOffset, nuint* totalLength, byte** data );

	/// <summary>Copies a block buffer's bytes.</summary>
	[DllImport( CoreMedia, EntryPoint = "CMBlockBufferCopyDataBytes" )]
	internal static extern int BlockBufferCopyDataBytes( nint block, nuint offset, nuint length, void* destination );

	/// <summary>Creates a ready sample buffer.</summary>
	[DllImport( CoreMedia, EntryPoint = "CMSampleBufferCreateReady" )]
	internal static extern int SampleBufferCreateReady( nint allocator, nint block, nint format, nint samples, nint timingCount, SampleTiming* timing, nint sizeCount, nuint* sizes, nint* sample );

	/// <summary>Gets a sample buffer's bytes.</summary>
	[DllImport( CoreMedia, EntryPoint = "CMSampleBufferGetDataBuffer" )]
	internal static extern nint SampleBufferGetDataBuffer( nint sample );

	/// <summary>Gets a sample buffer's format description.</summary>
	[DllImport( CoreMedia, EntryPoint = "CMSampleBufferGetFormatDescription" )]
	internal static extern nint SampleBufferGetFormatDescription( nint sample );

	/// <summary>Gets a sample buffer's per-sample attachments.</summary>
	[DllImport( CoreMedia, EntryPoint = "CMSampleBufferGetSampleAttachmentsArray" )]
	internal static extern nint SampleBufferGetSampleAttachmentsArray( nint sample, [MarshalAs( UnmanagedType.U1 )] bool create );

	/// <summary>Takes a buffer from a pool.</summary>
	[DllImport( CoreVideo, EntryPoint = "CVPixelBufferPoolCreatePixelBuffer" )]
	internal static extern int PixelBufferPoolCreatePixelBuffer( nint allocator, nint pool, nint* buffer );

	/// <summary>Locks a pixel buffer's memory.</summary>
	[DllImport( CoreVideo, EntryPoint = "CVPixelBufferLockBaseAddress" )]
	internal static extern int PixelBufferLockBaseAddress( nint buffer, ulong flags );

	/// <summary>Unlocks a pixel buffer's memory.</summary>
	[DllImport( CoreVideo, EntryPoint = "CVPixelBufferUnlockBaseAddress" )]
	internal static extern int PixelBufferUnlockBaseAddress( nint buffer, ulong flags );

	/// <summary>Points at a plane of a locked pixel buffer.</summary>
	[DllImport( CoreVideo, EntryPoint = "CVPixelBufferGetBaseAddressOfPlane" )]
	internal static extern void* PixelBufferGetBaseAddressOfPlane( nint buffer, nuint plane );

	/// <summary>Gets a plane's row length in bytes.</summary>
	[DllImport( CoreVideo, EntryPoint = "CVPixelBufferGetBytesPerRowOfPlane" )]
	internal static extern nuint PixelBufferGetBytesPerRowOfPlane( nint buffer, nuint plane );

	/// <summary>Gets a plane's height in rows.</summary>
	[DllImport( CoreVideo, EntryPoint = "CVPixelBufferGetHeightOfPlane" )]
	internal static extern nuint PixelBufferGetHeightOfPlane( nint buffer, nuint plane );

	/// <summary>Gets a pixel buffer's width.</summary>
	[DllImport( CoreVideo, EntryPoint = "CVPixelBufferGetWidth" )]
	internal static extern nuint PixelBufferGetWidth( nint buffer );

	/// <summary>Gets a pixel buffer's height.</summary>
	[DllImport( CoreVideo, EntryPoint = "CVPixelBufferGetHeight" )]
	internal static extern nuint PixelBufferGetHeight( nint buffer );

	/// <summary>Gets a pixel buffer's pixel format.</summary>
	[DllImport( CoreVideo, EntryPoint = "CVPixelBufferGetPixelFormatType" )]
	internal static extern uint PixelBufferGetPixelFormatType( nint buffer );

	/// <summary>Counts an array.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFArrayGetCount" )]
	internal static extern nint ArrayGetCount( nint array );

	/// <summary>Reads an array's item.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFArrayGetValueAtIndex" )]
	internal static extern nint ArrayGetValueAtIndex( nint array, nint index );

	/// <summary>Reads a dictionary's value.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFDictionaryGetValue" )]
	internal static extern nint DictionaryGetValue( nint dictionary, nint key );

	/// <summary>Reads a boolean.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFBooleanGetValue" )]
	[return: MarshalAs( UnmanagedType.U1 )]
	internal static extern bool BooleanGetValue( nint boolean );

	/// <summary>Retains a Core Foundation object and returns it.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFRetain" )]
	internal static extern nint Retain( nint value );

	/// <summary>Creates a dictionary.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFDictionaryCreate" )]
	private static extern nint DictionaryCreate( nint allocator, nint* keys, nint* values, nint count, nint keyCallbacks, nint valueCallbacks );

	/// <summary>Creates a number.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFNumberCreate" )]
	private static extern nint NumberCreate( nint allocator, int type, void* value );

	/// <summary>Releases a Core Foundation object.</summary>
	[DllImport( CoreFoundation )]
	private static extern void CFRelease( nint value );
}

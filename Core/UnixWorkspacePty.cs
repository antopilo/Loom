using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Lokn.Core;

/// <summary>Runs one Linux or macOS terminal session and delivers output before its exit callback.</summary>
internal sealed partial class UnixWorkspacePty : IWorkspacePty
{
	/// <summary>Defines the errno reported when a signal interrupts the operation.</summary>
	private const int Interrupted = 4;

	/// <summary>Defines the errno reported for a process that is gone.</summary>
	private const int NoSuchProcess = 3;

	/// <summary>Defines the signal that ends the terminal session.</summary>
	private const int HangupSignal = 1;

	/// <summary>Defines the pidfd_open system call number, the same on every Linux architecture .NET runs on.</summary>
	private const nint PidFdOpenCall = 434;

	/// <summary>Defines the file descriptor flag request, F_SETFD, the same on Linux and macOS.</summary>
	private const int SetDescriptorFlags = 2;

	/// <summary>Defines the file status flag request, F_SETFL, the same on Linux and macOS.</summary>
	private const int SetStatusFlags = 4;

	/// <summary>Defines the descriptor flag that closes it in programs this process starts, FD_CLOEXEC.</summary>
	private const int CloseOnExec = 1;

	/// <summary>Defines the open mode for reading and writing, O_RDWR.</summary>
	private const int ReadWrite = 2;

	/// <summary>Stores the terminal master, the wakeup read end, the wakeup write end (the same eventfd on Linux) and the child exit descriptor, -1 when
	/// the child ended before it could be watched.</summary>
	private readonly int _master, _wakeup, _wakeupWriter, _process;

	/// <summary>Stores the session leader to signal and reap.</summary>
	private readonly int _pid;

	/// <summary>Serializes input and resize against descriptor cleanup.</summary>
	private readonly Lock _gate = new();

	/// <summary>Queues input so the caller never waits for the child to read.</summary>
	private readonly Queue<byte[]> _writes = new();

	/// <summary>Receives decoded output on the terminal thread.</summary>
	private readonly Action<string> _onOutput;

	/// <summary>Receives the exit code on the terminal thread.</summary>
	private readonly Action<int> _onExited;

	/// <summary>Tracks whether disposal has requested a hangup.</summary>
	private bool _stopping;

	/// <summary>Tracks whether the terminal thread has closed the descriptors.</summary>
	private bool _closed;

	/// <summary>Starts the terminal thread with the open descriptors.</summary>
	private UnixWorkspacePty( int master, (int Read, int Write) wakeup, int process, int pid, Action<string> output, Action<int> exited )
	{
		(_master, _wakeup, _wakeupWriter, _process, _pid) = (master, wakeup.Read, wakeup.Write, process, pid);
		(_onOutput, _onExited) = (output, exited);
		new Thread( Run ) { IsBackground = true, Name = "Terminal I/O" }.Start();
	}

	/// <summary>Gets the terminal driver request that sets the window size, TIOCSWINSZ.</summary>
	private static nuint SetWindowSize => OperatingSystem.IsMacOS() ? 0x80087467 : 0x5414;

	/// <summary>Gets the open flag that keeps a terminal from becoming the opener's controlling terminal, O_NOCTTY.</summary>
	private static int NoControllingTerminal => OperatingSystem.IsMacOS() ? 0x20000 : 0x100;

	/// <summary>Gets the status flag for reads and writes that never wait, O_NONBLOCK.</summary>
	private static int NonBlocking => OperatingSystem.IsMacOS() ? 0x4 : 0x800;

	/// <summary>Gets whether variadic C arguments go on the stack rather than in registers, as on Apple silicon.</summary>
	private static bool HasStackVariadics => OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

	/// <summary>Starts a program with its own session and controlling terminal.</summary>
	internal static unsafe UnixWorkspacePty Start( string file, IReadOnlyList<string> arguments, string? directory, int columns, int rows,
		IReadOnlyDictionary<string, string>? environment, Action<string> output, Action<int> exited )
	{
		if ( !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS() )
			throw new PlatformNotSupportedException( "Local Unix terminals require Linux or macOS." );

		ArgumentException.ThrowIfNullOrWhiteSpace( file );
		var name = stackalloc byte[128];
		var master = CheckErrno( PosixOpenPt( ReadWrite | NoControllingTerminal ), "posix_openpt" );
		var slave = -1;
		(int Read, int Write) wakeup = (-1, -1);
		var process = -1;
		var pid = 0;
		try
		{
			CheckErrno( GrantPt( master ), "grantpt" );
			CheckErrno( UnlockPt( master ), "unlockpt" );
			// glibc returns the error number; macOS returns -1 and sets errno.
			var named = PtsName( master, name, 128 );
			Check( named < 0 ? Marshal.GetLastPInvokeError() : named, "ptsname_r" );
			slave = CheckErrno( Open( name, ReadWrite | NoControllingTerminal ), "open" );
			ApplySize( master, columns, rows );
			CheckErrno( Fcntl( master, SetDescriptorFlags, CloseOnExec ), "fcntl" );
			CheckErrno( Fcntl( slave, SetDescriptorFlags, CloseOnExec ), "fcntl" );
			CheckErrno( Fcntl( master, SetStatusFlags, NonBlocking ), "fcntl" );
			wakeup = OpenWakeup();
			pid = Spawn( file, arguments, directory, environment, master, slave, name );
			process = WatchExit( pid );
			return new( master, wakeup, process, pid, output, exited );
		}
		catch
		{
			if ( pid != 0 )
				HangUp( pid );
			Close( master );
			if ( process >= 0 )
				Close( process );
			CloseWakeup( wakeup );
			if ( pid != 0 )
				_ = Task.Run( () => Reap( pid ) );
			throw;
		}
		finally
		{
			if ( slave >= 0 )
				Close( slave );
		}
	}

	/// <summary>Queues text as UTF-8 for the running program.</summary>
	public void Write( string text )
	{
		lock ( _gate )
		{
			if ( _closed || _stopping || text.Length == 0 )
				return;

			_writes.Enqueue( Encoding.UTF8.GetBytes( text ) );
			Wake();
		}
	}

	/// <summary>Changes the terminal size and notifies the foreground process group.</summary>
	public void Resize( int columns, int rows )
	{
		lock ( _gate )
		{
			if ( !_closed && !_stopping )
				ApplySize( _master, columns, rows );
		}
	}

	/// <summary>Requests a hangup and wakes the terminal thread without waiting.</summary>
	public void Dispose()
	{
		lock ( _gate )
		{
			if ( _closed || _stopping )
				return;

			_stopping = true;
			HangUp( _pid );
			Wake();
		}
	}

	/// <summary>Signals the terminal thread while the descriptor is still open.</summary>
	/// <remarks>An eventfd takes an 8-byte count; a pipe takes the same bytes as a message. A full pipe already has the thread awake, so a failed write
	/// loses nothing.</remarks>
	private unsafe void Wake()
	{
		ulong increment = 1;
		while ( WriteFd( _wakeupWriter, &increment, sizeof( ulong ) ) < 0 && Marshal.GetLastPInvokeError() == Interrupted ) { }
	}

	/// <summary>Transfers terminal data until the child exits or the session is disposed.</summary>
	private unsafe void Run()
	{
		var descriptors = stackalloc PollDescriptor[3] { new( _master, PollEvents.Input ), new( _wakeup, PollEvents.Input ), new( _process, PollEvents.Input ) };
		// Several wakeups wait in a pipe at once; an eventfd hands back one count.
		var wakeups = stackalloc ulong[8];
		var bytes = new byte[64 * 1024];
		var characters = new char[Encoding.UTF8.GetMaxCharCount( bytes.Length )];
		var decoder = Encoding.UTF8.GetDecoder();
		byte[]? pending = null;
		var offset = 0;
		var exited = _process < 0;
		try
		{
			while ( true )
			{
				descriptors[0].Events = PollEvents.Input | (pending is not null ? PollEvents.Output : 0);
				// A child that ended before it was watched leaves only its output to read.
				if ( Poll( descriptors, 3, exited ? 0 : -1 ) < 0 )
				{
					if ( Marshal.GetLastPInvokeError() == Interrupted )
						continue;
					break;
				}

				var wake = descriptors[1].Ready != 0;
				if ( wake )
					ReadFd( _wakeup, wakeups, 8 * sizeof( ulong ) );

				bool stopping;
				lock ( _gate )
					stopping = _stopping;
				exited |= descriptors[2].Ready != 0;
				var finished = stopping || exited;
				var events = descriptors[0].Ready;
				if ( finished || (events & (PollEvents.Input | PollEvents.End)) != 0 )
				{
					var drain = !stopping && (finished || (events & PollEvents.End) != 0);
					fixed ( byte* buffer = bytes )
					{
						while ( true )
						{
							var count = (int)ReadFd( _master, buffer, (nuint)bytes.Length );
							if ( count < 0 && Marshal.GetLastPInvokeError() == Interrupted )
								continue;
							if ( count <= 0 )
								break;

							var length = decoder.GetChars( bytes, 0, count, characters, 0, flush: false );
							if ( length > 0 )
								_onOutput( new string( characters, 0, length ) );
							if ( !drain || Volatile.Read( ref _stopping ) )
								break;
						}
					}
				}

				if ( finished )
					break;

				if ( (events & PollEvents.End) != 0 )
					descriptors[0].Fd = -1;
				else if ( descriptors[0].Fd >= 0 && (wake || (events & PollEvents.Output) != 0) )
					WritePending( ref pending, ref offset );
			}

			var tail = decoder.GetChars( [], 0, 0, characters, 0, flush: true );
			if ( tail > 0 )
				_onOutput( new string( characters, 0, tail ) );
		}
		finally
		{
			lock ( _gate )
			{
				if ( !_stopping && !exited )
					HangUp( _pid );
				_closed = true;
				_writes.Clear();
				Close( _master );
				CloseWakeup( (_wakeup, _wakeupWriter) );
				if ( _process >= 0 )
					Close( _process );
			}
			_onExited( Reap( _pid ) );
		}
	}

	/// <summary>Writes queued bytes in order until the terminal input buffer is full.</summary>
	private unsafe void WritePending( ref byte[]? pending, ref int offset )
	{
		while ( true )
		{
			if ( pending is null )
			{
				lock ( _gate )
				{
					if ( _stopping || !_writes.TryDequeue( out pending ) )
						return;
				}
				offset = 0;
			}

			fixed ( byte* data = pending )
			{
				var count = (int)WriteFd( _master, data + offset, (nuint)(pending.Length - offset) );
				if ( count < 0 && Marshal.GetLastPInvokeError() == Interrupted )
					continue;
				if ( count <= 0 )
					return;
				offset += count;
			}

			if ( offset == pending.Length )
				pending = null;
		}
	}

	/// <summary>Opens the descriptor pair that wakes the terminal thread: an eventfd on Linux, a pipe on macOS, which has no eventfd. Both ends never block
	/// and close in started programs.</summary>
	private static unsafe (int Read, int Write) OpenWakeup()
	{
		if ( !OperatingSystem.IsMacOS() )
		{
			const int EventCloseOnExec = 0x80000;
			var counter = CheckErrno( EventFd( 0, EventCloseOnExec | NonBlocking ), "eventfd" );
			return (counter, counter);
		}

		var ends = stackalloc int[2];
		CheckErrno( Pipe( ends ), "pipe" );
		try
		{
			for ( var index = 0; index < 2; index++ )
			{
				CheckErrno( Fcntl( ends[index], SetDescriptorFlags, CloseOnExec ), "fcntl" );
				CheckErrno( Fcntl( ends[index], SetStatusFlags, NonBlocking ), "fcntl" );
			}
			return (ends[0], ends[1]);
		}
		catch
		{
			CloseWakeup( (ends[0], ends[1]) );
			throw;
		}
	}

	/// <summary>Closes the wakeup descriptors once, whether they are one eventfd or a pipe's two ends.</summary>
	private static void CloseWakeup( (int Read, int Write) wakeup )
	{
		if ( wakeup.Read >= 0 )
			Close( wakeup.Read );
		if ( wakeup.Write >= 0 && wakeup.Write != wakeup.Read )
			Close( wakeup.Write );
	}

	/// <summary>Opens a pollable descriptor that becomes readable when the child exits: a pidfd on Linux, a kqueue watching the process on macOS, which
	/// has no pidfd. Returns -1 when the child already exited, which macOS reports instead of watching it.</summary>
	private static unsafe int WatchExit( int pid )
	{
		if ( !OperatingSystem.IsMacOS() )
			return CheckErrno( (int)PidFdOpen( PidFdOpenCall, pid, 0 ), "pidfd_open" );

		const short ProcessFilter = -5;
		const ushort Add = 0x1;
		const uint ExitNote = 0x80000000;
		var queue = CheckErrno( KQueue(), "kqueue" );
		var change = new KernelEvent { Ident = (nuint)pid, Filter = ProcessFilter, Flags = Add, FilterFlags = ExitNote };
		if ( KEvent( queue, &change, 1, null, 0, null ) >= 0 )
			return queue;

		var error = Marshal.GetLastPInvokeError();
		Close( queue );
		if ( error == NoSuchProcess )
			return -1;

		Check( error, "kevent" );
		return -1;
	}

	/// <summary>Sends SIGHUP to the session leader before reaping it.</summary>
	private static void HangUp( int pid ) => Kill( pid, HangupSignal );

	/// <summary>Reaps a child and converts its wait status to a shell exit code.</summary>
	private static int Reap( int pid )
	{
		int result, status;
		do
			result = WaitPid( pid, out status, 0 );
		while ( result < 0 && Marshal.GetLastPInvokeError() == Interrupted );

		var signal = status & 0x7f;
		return result < 0 ? -1 : signal == 0 ? (status >> 8) & 0xff : 128 + signal;
	}

	/// <summary>Spawns a session leader that acquires its controlling terminal on open.</summary>
	private static unsafe int Spawn( string file, IReadOnlyList<string> arguments, string? directory, IReadOnlyDictionary<string, string>? extra,
		int master, int slave, byte* name )
	{
		// glibc reserves 336 bytes for attributes and up to 80 for file actions on supported Linux architectures; on macOS each is a pointer that the init
		// call sets to storage it allocates.
		var attributes = stackalloc nint[336 / sizeof( nint )];
		var actions = stackalloc nint[80 / sizeof( nint )];
		Check( SpawnAttributesInit( attributes ), "posix_spawnattr_init" );
		try
		{
			// macOS keeps only the descriptors the file actions set up, so none of the application's leak into the shell.
			const short MacSetSession = 0x400, MacCloseOtherDescriptors = 0x4000, LinuxSetSession = 0x80;
			Check( SpawnAttributesSetFlags( attributes, (short)(OperatingSystem.IsMacOS() ? MacSetSession | MacCloseOtherDescriptors : LinuxSetSession) ), "posix_spawnattr_setflags" );
			Check( SpawnActionsInit( actions ), "posix_spawn_file_actions_init" );
			try
			{
				Check( SpawnActionsClose( actions, master ), "posix_spawn_file_actions_addclose" );
				Check( SpawnActionsClose( actions, slave ), "posix_spawn_file_actions_addclose" );
				// Opening without O_NOCTTY in the new session makes the slave its controlling terminal.
				Check( SpawnActionsOpen( actions, 0, name, ReadWrite, 0 ), "posix_spawn_file_actions_addopen" );
				Check( SpawnActionsDup( actions, 0, 1 ), "posix_spawn_file_actions_adddup2" );
				Check( SpawnActionsDup( actions, 0, 2 ), "posix_spawn_file_actions_adddup2" );
				if ( directory is not null )
					Check( SpawnActionsChdir( actions, directory ), "posix_spawn_file_actions_addchdir_np" );

				var args = new string[arguments.Count + 1];
				args[0] = file;
				for ( var index = 0; index < arguments.Count; index++ )
					args[index + 1] = arguments[index];
				var variables = Environment.GetEnvironmentVariables();
				variables["TERM"] = "xterm-256color";
				variables["COLORTERM"] = "truecolor";
				if ( OperatingSystem.IsMacOS() )
					AddLocale( variables );
				if ( extra is not null )
				{
					foreach ( var (key, value) in extra )
						variables[key] = value;
				}

				var environment = new string[variables.Count];
				var entryIndex = 0;
				foreach ( DictionaryEntry entry in variables )
					environment[entryIndex++] = $"{entry.Key}={entry.Value}";

				fixed ( byte* argBytes = new byte[GetVectorSize( args )] )
				fixed ( byte* envBytes = new byte[GetVectorSize( environment )] )
				fixed ( byte** argv = new byte*[args.Length + 1] )
				fixed ( byte** envp = new byte*[environment.Length + 1] )
				{
					EncodeVector( args, argBytes, argv );
					EncodeVector( environment, envBytes, envp );
					Check( PosixSpawn( out var pid, argv[0], actions, attributes, argv, envp ), "posix_spawnp" );
					return pid;
				}
			}
			finally
			{
				SpawnActionsDestroy( actions );
			}
		}
		finally
		{
			SpawnAttributesDestroy( attributes );
		}
	}

	/// <summary>Sets LANG from the user's region when no locale variable is set, as Terminal does: an application started from the Finder gets none, and
	/// without one shells and programs treat typed and printed UTF-8 as single bytes.</summary>
	private static void AddLocale( IDictionary variables )
	{
		if ( variables["LANG"] is string { Length: > 0 } || variables["LC_ALL"] is string { Length: > 0 } || variables["LC_CTYPE"] is string { Length: > 0 } )
			return;

		var locale = CultureInfo.CurrentCulture.Name.Replace( '-', '_' ) + ".UTF-8";
		variables["LANG"] = Directory.Exists( Path.Combine( "/usr/share/locale", locale ) ) ? locale : "en_US.UTF-8";
	}

	/// <summary>Counts the UTF-8 bytes and null terminators for a native string vector.</summary>
	private static int GetVectorSize( string[] values )
	{
		var size = 0;
		foreach ( var value in values )
			size = checked(size + Encoding.UTF8.GetByteCount( value ) + 1);
		return size;
	}

	/// <summary>Writes UTF-8 strings into zeroed storage and records their addresses.</summary>
	private static unsafe void EncodeVector( string[] values, byte* storage, byte** pointers )
	{
		for ( var index = 0; index < values.Length; index++ )
		{
			var value = values[index];
			pointers[index] = storage;
			storage += Encoding.UTF8.GetBytes( value, new Span<byte>( storage, Encoding.UTF8.GetByteCount( value ) ) ) + 1;
		}
	}

	/// <summary>Sets the terminal size, clamped to the range the terminal driver accepts.</summary>
	private static unsafe void ApplySize( int fd, int columns, int rows )
	{
		var size = new WindowSize( (ushort)Math.Clamp( rows, 1, ushort.MaxValue ), (ushort)Math.Clamp( columns, 1, ushort.MaxValue ), 0, 0 );
		if ( HasStackVariadics )
			IoctlStacked( fd, SetWindowSize, 0, 0, 0, 0, 0, 0, &size );
		else
			Ioctl( fd, SetWindowSize, &size );
	}

	/// <summary>Sets a descriptor or status flag through <c>fcntl</c>, whose value is a variadic argument.</summary>
	private static int Fcntl( int fd, int command, int value ) =>
		HasStackVariadics ? FcntlStacked( fd, command, 0, 0, 0, 0, 0, 0, value ) : FcntlDirect( fd, command, value );

	/// <summary>Checks a native return value that reports failure through errno.</summary>
	private static int CheckErrno( int result, string operation )
	{
		if ( result < 0 )
			Check( Marshal.GetLastPInvokeError(), operation );
		return result;
	}

	/// <summary>Reports a native error through the workspace start contract.</summary>
	private static void Check( int error, string operation )
	{
		if ( error != 0 )
			throw new Win32Exception( error, $"{operation}: {new Win32Exception( error ).Message}" );
	}

	/// <summary>Defines the size passed to the terminal driver, the same on Linux and macOS.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private readonly record struct WindowSize( ushort Rows, ushort Columns, ushort PixelWidth, ushort PixelHeight );

	/// <summary>Defines one change or event of a macOS kqueue, <c>struct kevent</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct KernelEvent
	{
		/// <summary>Names what the filter watches; a process ID for the process filter.</summary>
		public nuint Ident;

		/// <summary>Names the filter.</summary>
		public short Filter;

		/// <summary>Names the actions, such as adding the watch.</summary>
		public ushort Flags;

		/// <summary>Names the filter's events, such as the process exit.</summary>
		public uint FilterFlags;

		/// <summary>Receives the filter's data.</summary>
		public nint Data;

		/// <summary>Passes through an opaque caller value.</summary>
		public nint UserData;
	}

	/// <summary>Defines one entry in the native poll array.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct PollDescriptor( int fd, PollEvents events )
	{
		/// <summary>Names the file descriptor, or -1 to skip it.</summary>
		public int Fd = fd;

		/// <summary>Names the requested events.</summary>
		public PollEvents Events = events;

		/// <summary>Receives the reported events.</summary>
		public PollEvents Ready = 0;
	}

	/// <summary>Names poll event flags, the same on Linux and macOS.</summary>
	[Flags]
	private enum PollEvents : short
	{
		/// <summary>Reports readable input.</summary>
		Input = 0x01,

		/// <summary>Reports writable output.</summary>
		Output = 0x04,

		/// <summary>Reports error, hangup or an invalid descriptor.</summary>
		End = 0x08 | 0x10 | 0x20,
	}

	/// <summary>Opens a new PTY master.</summary>
	[LibraryImport( "libc", EntryPoint = "posix_openpt", SetLastError = true )]
	private static partial int PosixOpenPt( int flags );

	/// <summary>Gives the user ownership of the PTY slave.</summary>
	[LibraryImport( "libc", EntryPoint = "grantpt", SetLastError = true )]
	private static partial int GrantPt( int master );

	/// <summary>Allows the PTY slave to be opened.</summary>
	[LibraryImport( "libc", EntryPoint = "unlockpt", SetLastError = true )]
	private static partial int UnlockPt( int master );

	/// <summary>Writes the PTY slave path; returns 0 on success, else an error number on Linux and -1 with errno on macOS.</summary>
	[LibraryImport( "libc", EntryPoint = "ptsname_r", SetLastError = true )]
	private static unsafe partial int PtsName( int master, byte* name, nuint length );

	/// <summary>Opens a path.</summary>
	[LibraryImport( "libc", EntryPoint = "open", SetLastError = true )]
	private static unsafe partial int Open( byte* path, int flags );

	/// <summary>Sets flags on a file descriptor where variadic arguments go in registers.</summary>
	[LibraryImport( "libc", EntryPoint = "fcntl", SetLastError = true )]
	private static partial int FcntlDirect( int fd, int command, int flags );

	/// <summary>Sets flags on a file descriptor on Apple silicon: six unused register arguments push the value to the stack, where a variadic argument
	/// goes.</summary>
	[LibraryImport( "libc", EntryPoint = "fcntl", SetLastError = true )]
	private static partial int FcntlStacked( int fd, int command, nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, nint flags );

	/// <summary>Sends a control request to the terminal driver where variadic arguments go in registers.</summary>
	[LibraryImport( "libc", EntryPoint = "ioctl" )]
	private static unsafe partial int Ioctl( int fd, nuint request, WindowSize* size );

	/// <summary>Sends a control request to the terminal driver on Apple silicon, with the argument pushed to the stack as for <see cref="FcntlStacked"/>.</summary>
	[LibraryImport( "libc", EntryPoint = "ioctl" )]
	private static unsafe partial int IoctlStacked( int fd, nuint request, nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, WindowSize* size );

	/// <summary>Creates a pollable wakeup counter on Linux.</summary>
	[LibraryImport( "libc", EntryPoint = "eventfd", SetLastError = true )]
	private static partial int EventFd( uint value, int flags );

	/// <summary>Creates a pipe, the macOS wakeup.</summary>
	[LibraryImport( "libc", EntryPoint = "pipe", SetLastError = true )]
	private static unsafe partial int Pipe( int* ends );

	/// <summary>Opens a pollable descriptor for child exit through <c>syscall</c>, since glibc exports <c>pidfd_open</c> only from 2.36.</summary>
	[LibraryImport( "libc", EntryPoint = "syscall", SetLastError = true )]
	private static partial nint PidFdOpen( nint number, int pid, uint flags );

	/// <summary>Creates a macOS kernel event queue.</summary>
	[LibraryImport( "libc", EntryPoint = "kqueue", SetLastError = true )]
	private static partial int KQueue();

	/// <summary>Registers changes with a macOS kernel event queue, or reads its events.</summary>
	[LibraryImport( "libc", EntryPoint = "kevent", SetLastError = true )]
	private static unsafe partial int KEvent( int queue, KernelEvent* changes, int changeCount, KernelEvent* events, int eventCount, void* timeout );

	/// <summary>Waits for descriptor events.</summary>
	[LibraryImport( "libc", EntryPoint = "poll", SetLastError = true )]
	private static unsafe partial int Poll( PollDescriptor* descriptors, nuint count, int timeout );

	/// <summary>Reads available bytes from a descriptor.</summary>
	[LibraryImport( "libc", EntryPoint = "read", SetLastError = true )]
	private static unsafe partial nint ReadFd( int fd, void* buffer, nuint count );

	/// <summary>Writes available bytes to a descriptor.</summary>
	[LibraryImport( "libc", EntryPoint = "write", SetLastError = true )]
	private static unsafe partial nint WriteFd( int fd, void* buffer, nuint count );

	/// <summary>Closes a descriptor.</summary>
	[LibraryImport( "libc", EntryPoint = "close" )]
	private static partial int Close( int fd );

	/// <summary>Sends a signal to a process.</summary>
	[LibraryImport( "libc", EntryPoint = "kill" )]
	private static partial int Kill( int pid, int signal );

	/// <summary>Collects a child's wait status.</summary>
	[LibraryImport( "libc", EntryPoint = "waitpid", SetLastError = true )]
	private static partial int WaitPid( int pid, out int status, int options );

	/// <summary>Initializes the spawn attributes.</summary>
	[LibraryImport( "libc", EntryPoint = "posix_spawnattr_init" )]
	private static unsafe partial int SpawnAttributesInit( nint* attributes );

	/// <summary>Frees the spawn attributes.</summary>
	[LibraryImport( "libc", EntryPoint = "posix_spawnattr_destroy" )]
	private static unsafe partial int SpawnAttributesDestroy( nint* attributes );

	/// <summary>Sets the spawn flags.</summary>
	[LibraryImport( "libc", EntryPoint = "posix_spawnattr_setflags" )]
	private static unsafe partial int SpawnAttributesSetFlags( nint* attributes, short flags );

	/// <summary>Initializes a list of child actions.</summary>
	[LibraryImport( "libc", EntryPoint = "posix_spawn_file_actions_init" )]
	private static unsafe partial int SpawnActionsInit( nint* actions );

	/// <summary>Frees a list of child actions.</summary>
	[LibraryImport( "libc", EntryPoint = "posix_spawn_file_actions_destroy" )]
	private static unsafe partial int SpawnActionsDestroy( nint* actions );

	/// <summary>Closes a descriptor in the child before opening the controlling terminal.</summary>
	[LibraryImport( "libc", EntryPoint = "posix_spawn_file_actions_addclose" )]
	private static unsafe partial int SpawnActionsClose( nint* actions, int fd );

	/// <summary>Adds a child action to open a path on a descriptor.</summary>
	[LibraryImport( "libc", EntryPoint = "posix_spawn_file_actions_addopen" )]
	private static unsafe partial int SpawnActionsOpen( nint* actions, int fd, byte* path, int flags, uint mode );

	/// <summary>Adds a child action to duplicate a descriptor.</summary>
	[LibraryImport( "libc", EntryPoint = "posix_spawn_file_actions_adddup2" )]
	private static unsafe partial int SpawnActionsDup( nint* actions, int from, int to );

	/// <summary>Adds a child action to set the working directory.</summary>
	[LibraryImport( "libc", EntryPoint = "posix_spawn_file_actions_addchdir_np", StringMarshalling = StringMarshalling.Utf8 )]
	private static unsafe partial int SpawnActionsChdir( nint* actions, string path );

	/// <summary>Starts the program directly or searches PATH for its name.</summary>
	[LibraryImport( "libc", EntryPoint = "posix_spawnp" )]
	private static unsafe partial int PosixSpawn( out int pid, byte* file, nint* actions, nint* attributes, byte** argv, byte** envp );
}

using System.Runtime.InteropServices;

namespace QQPlayer.Playback.Interop;

/// <summary>P/Invoke surface of libmpv-2.dll (mpv client API, cdecl).</summary>
internal static partial class MpvNative
{
    private const string Lib = "libmpv-2";

    // ---------- mpv_format ----------
    public const int FORMAT_NONE = 0;
    public const int FORMAT_STRING = 1;
    public const int FORMAT_OSD_STRING = 2;
    public const int FORMAT_FLAG = 3;
    public const int FORMAT_INT64 = 4;
    public const int FORMAT_DOUBLE = 5;
    public const int FORMAT_NODE = 6;
    public const int FORMAT_NODE_ARRAY = 7;
    public const int FORMAT_NODE_MAP = 8;
    public const int FORMAT_BYTE_ARRAY = 9;

    // ---------- mpv_event_id ----------
    public const int EVENT_NONE = 0;
    public const int EVENT_SHUTDOWN = 1;
    public const int EVENT_LOG_MESSAGE = 2;
    public const int EVENT_GET_PROPERTY_REPLY = 3;
    public const int EVENT_SET_PROPERTY_REPLY = 4;
    public const int EVENT_COMMAND_REPLY = 5;
    public const int EVENT_START_FILE = 6;
    public const int EVENT_END_FILE = 7;
    public const int EVENT_FILE_LOADED = 8;
    public const int EVENT_IDLE = 11;
    public const int EVENT_TICK = 14;
    public const int EVENT_CLIENT_MESSAGE = 16;
    public const int EVENT_VIDEO_RECONFIG = 17;
    public const int EVENT_AUDIO_RECONFIG = 18;
    public const int EVENT_SEEK = 20;
    public const int EVENT_PLAYBACK_RESTART = 21;
    public const int EVENT_PROPERTY_CHANGE = 22;
    public const int EVENT_QUEUE_OVERFLOW = 24;
    public const int EVENT_HOOK = 25;

    // ---------- mpv_end_file_reason ----------
    public const int END_FILE_REASON_EOF = 0;
    public const int END_FILE_REASON_STOP = 2;
    public const int END_FILE_REASON_QUIT = 3;
    public const int END_FILE_REASON_ERROR = 4;
    public const int END_FILE_REASON_REDIRECT = 5;

    // ---------- mpv_error ----------
    public const int ERROR_SUCCESS = 0;
    public const int ERROR_EVENT_QUEUE_FULL = -1;
    public const int ERROR_NOMEM = -2;
    public const int ERROR_UNINITIALIZED = -3;
    public const int ERROR_INVALID_PARAMETER = -4;
    public const int ERROR_OPTION_NOT_FOUND = -5;
    public const int ERROR_OPTION_FORMAT = -6;
    public const int ERROR_OPTION_ERROR = -7;
    public const int ERROR_PROPERTY_NOT_FOUND = -8;
    public const int ERROR_PROPERTY_FORMAT = -9;
    public const int ERROR_PROPERTY_UNAVAILABLE = -10;
    public const int ERROR_PROPERTY_ERROR = -11;
    public const int ERROR_COMMAND = -12;
    public const int ERROR_LOADING_FAILED = -13;
    public const int ERROR_AO_INIT_FAILED = -14;
    public const int ERROR_VO_INIT_FAILED = -15;
    public const int ERROR_NOTHING_TO_PLAY = -16;
    public const int ERROR_UNKNOWN_FORMAT = -17;
    public const int ERROR_UNSUPPORTED = -18;
    public const int ERROR_NOT_IMPLEMENTED = -19;

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEvent
    {
        public int EventId;
        public int Error;
        public ulong ReplyUserdata;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventProperty
    {
        public IntPtr Name;   // const char*
        public int Format;    // mpv_format
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventEndFile
    {
        public int Reason;
        public int Error;
        public long PlaylistEntryId;
        public long PlaylistInsertId;
        public int PlaylistInsertNumEntries;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventStartFile
    {
        public long PlaylistEntryId;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventLogMessage
    {
        public IntPtr Prefix;   // const char*
        public IntPtr Level;    // const char*
        public IntPtr Text;     // const char*
        public int LogLevel;    // mpv_log_level
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventCommand
    {
        public long Id;
        public IntPtr Result;
    }

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr mpv_create();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_initialize(IntPtr ctx);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_terminate_destroy(IntPtr ctx);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr mpv_create_client(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_option_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_command(IntPtr ctx, IntPtr args);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_command_async(IntPtr ctx, ulong replyUserdata, IntPtr args);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_command_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string args);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_property(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format,
        ref double data);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_property(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format,
        ref long data);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_property(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format,
        ref int data);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_property_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_get_property(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format,
        out double data);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_get_property(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format,
        out long data);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_get_property(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format,
        out int data);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr mpv_get_property_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_free(IntPtr data);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_observe_property(IntPtr ctx, ulong replyUserdata,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_unobserve_property(IntPtr ctx, ulong replyUserdata);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_wakeup(IntPtr ctx);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_request_log_messages(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string minLevel);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern long mpv_get_time_us(IntPtr ctx);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr mpv_error_string(int error);

    /// <summary>Marshals a command into a null-terminated UTF-8 string array and runs mpv_command.</summary>
    public static int Command(IntPtr ctx, IReadOnlyList<string> args)
    {
        var utf8 = new IntPtr[args.Count + 1];
        var allocs = new List<IntPtr>(args.Count);
        try
        {
            for (var i = 0; i < args.Count; i++)
            {
                var ptr = Marshal.StringToCoTaskMemUTF8(args[i]);
                allocs.Add(ptr);
                utf8[i] = ptr;
            }
            utf8[args.Count] = IntPtr.Zero;
            var array = Marshal.AllocHGlobal(IntPtr.Size * utf8.Length);
            try
            {
                Marshal.Copy(utf8, 0, array, utf8.Length);
                return mpv_command(ctx, array);
            }
            finally
            {
                Marshal.FreeHGlobal(array);
            }
        }
        finally
        {
            foreach (var a in allocs) Marshal.FreeCoTaskMem(a);
        }
    }

    public static int CommandAsync(IntPtr ctx, IReadOnlyList<string> args)
    {
        var utf8 = new IntPtr[args.Count + 1];
        var allocs = new List<IntPtr>(args.Count);
        for (var i = 0; i < args.Count; i++)
        {
            var ptr = Marshal.StringToCoTaskMemUTF8(args[i]);
            allocs.Add(ptr);
            utf8[i] = ptr;
        }
        utf8[args.Count] = IntPtr.Zero;
        var array = Marshal.AllocHGlobal(IntPtr.Size * utf8.Length);
        Marshal.Copy(utf8, 0, array, utf8.Length);
        var err = mpv_command_async(ctx, 0, array);
        // mpv reads the argv asynchronously on its event thread; free after the worker has processed it.
        _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ =>
        {
            try { Marshal.FreeHGlobal(array); } catch { }
            foreach (var a in allocs)
            {
                try { Marshal.FreeCoTaskMem(a); } catch { }
            }
        });
        return err;
    }

    public static string? ErrorString(int error)
    {
        var ptr = mpv_error_string(error);
        return ptr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(ptr);
    }
}

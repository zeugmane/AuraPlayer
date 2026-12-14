using System;
using System.Runtime.InteropServices;
using System.Text;

namespace AuraPlayer.Interop;

public enum MpvFormat : int
{
    None = 0,
    String = 1,
    OsdString = 2,
    Flag = 3,
    Int64 = 4,
    Double = 5,
    Node = 6,
    NodeArray = 7,
    NodeMap = 8,
    ByteArray = 9
}

public enum MpvEventId : int
{
    None = 0,
    Shutdown = 1,
    LogMessage = 2,
    GetPropertyReply = 3,
    SetPropertyReply = 4,
    CommandReply = 5,
    StartFile = 6,
    EndFile = 7,
    FileLoaded = 8,
    Idle = 11,
    Tick = 14,
    ClientMessage = 16,
    VideoReconfig = 17,
    AudioReconfig = 18,
    Seek = 20,
    PlaybackRestart = 21,
    PropertyChange = 22,
    QueueOverflow = 24,
    Hook = 25
}

[StructLayout(LayoutKind.Sequential)]
public struct MpvEvent
{
    public MpvEventId EventId;
    public int Error;
    public ulong ReplyUserdata;
    public IntPtr Data;
}

[StructLayout(LayoutKind.Sequential)]
public struct MpvEventProperty
{
    public IntPtr Name;
    public MpvFormat Format;
    public IntPtr Data;
}

[StructLayout(LayoutKind.Sequential)]
public struct MpvEventLogMessage
{
    public IntPtr Prefix;
    public IntPtr Level;
    public IntPtr Text;
    public int LogLevel;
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

public static unsafe class MpvNative
{
    private const string DllName = "libmpv-2.dll";

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr mpv_create();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_initialize(IntPtr ctx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_terminate_destroy(IntPtr ctx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_wakeup(IntPtr ctx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_free(IntPtr data);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr mpv_error_string(int error);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_option_string(IntPtr ctx, byte* name, byte* data);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_property_string(IntPtr ctx, byte* name, byte* data);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_property(IntPtr ctx, byte* name, MpvFormat format, void* data);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_property_async(IntPtr ctx, ulong replyUserdata, byte* name, MpvFormat format, void* data);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_get_property(IntPtr ctx, byte* name, MpvFormat format, void* data);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr mpv_get_property_string(IntPtr ctx, byte* name);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_observe_property(IntPtr ctx, ulong replyUserdata, byte* name, MpvFormat format);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_command(IntPtr ctx, byte** args);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_command_async(IntPtr ctx, ulong replyUserdata, byte** args);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_command_string(IntPtr ctx, byte* args);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_request_log_messages(IntPtr ctx, byte* minLevel);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);

    // Helper UTF-8 wrappers
    public static byte[] ToUtf8(string s)
    {
        var len = Encoding.UTF8.GetByteCount(s);
        var buf = new byte[len + 1];
        Encoding.UTF8.GetBytes(s, 0, s.Length, buf, 0);
        buf[len] = 0;
        return buf;
    }

    public static string? PtrToUtf8String(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return null;
        return Marshal.PtrToStringUTF8(ptr);
    }

    public static string GetErrorString(int err)
    {
        return PtrToUtf8String(mpv_error_string(err)) ?? $"mpv error {err}";
    }

    public static int SetOptionString(IntPtr ctx, string name, string value)
    {
        var nameBytes = ToUtf8(name);
        var valBytes = ToUtf8(value);
        fixed (byte* pName = nameBytes)
        fixed (byte* pVal = valBytes)
        {
            return mpv_set_option_string(ctx, pName, pVal);
        }
    }

    public static int SetPropertyString(IntPtr ctx, string name, string value)
    {
        var nameBytes = ToUtf8(name);
        var valBytes = ToUtf8(value);
        fixed (byte* pName = nameBytes)
        fixed (byte* pVal = valBytes)
        {
            return mpv_set_property_string(ctx, pName, pVal);
        }
    }

    public static int SetPropertyDouble(IntPtr ctx, string name, double value)
    {
        var nameBytes = ToUtf8(name);
        fixed (byte* pName = nameBytes)
        {
            return mpv_set_property(ctx, pName, MpvFormat.Double, &value);
        }
    }

    public static int SetPropertyInt64(IntPtr ctx, string name, long value)
    {
        var nameBytes = ToUtf8(name);
        fixed (byte* pName = nameBytes)
        {
            return mpv_set_property(ctx, pName, MpvFormat.Int64, &value);
        }
    }

    public static int SetPropertyFlag(IntPtr ctx, string name, bool value)
    {
        int flag = value ? 1 : 0;
        var nameBytes = ToUtf8(name);
        fixed (byte* pName = nameBytes)
        {
            return mpv_set_property(ctx, pName, MpvFormat.Flag, &flag);
        }
    }

    public static string? GetPropertyString(IntPtr ctx, string name)
    {
        var nameBytes = ToUtf8(name);
        fixed (byte* pName = nameBytes)
        {
            var ptr = mpv_get_property_string(ctx, pName);
            if (ptr == IntPtr.Zero) return null;
            try
            {
                return PtrToUtf8String(ptr);
            }
            finally
            {
                mpv_free(ptr);
            }
        }
    }

    public static bool TryGetPropertyInt64(IntPtr ctx, string name, out long value)
    {
        long result = 0;
        var nameBytes = ToUtf8(name);
        fixed (byte* pName = nameBytes)
        {
            int err = mpv_get_property(ctx, pName, MpvFormat.Int64, &result);
            value = result;
            return err >= 0;
        }
    }

    public static bool TryGetPropertyDouble(IntPtr ctx, string name, out double value)
    {
        double result = 0;
        var nameBytes = ToUtf8(name);
        fixed (byte* pName = nameBytes)
        {
            int err = mpv_get_property(ctx, pName, MpvFormat.Double, &result);
            value = result;
            return err >= 0;
        }
    }

    public static bool TryGetPropertyFlag(IntPtr ctx, string name, out bool value)
    {
        int result = 0;
        var nameBytes = ToUtf8(name);
        fixed (byte* pName = nameBytes)
        {
            int err = mpv_get_property(ctx, pName, MpvFormat.Flag, &result);
            value = result != 0;
            return err >= 0;
        }
    }

    public static int ObserveProperty(IntPtr ctx, ulong userdata, string name, MpvFormat format)
    {
        var nameBytes = ToUtf8(name);
        fixed (byte* pName = nameBytes)
        {
            return mpv_observe_property(ctx, userdata, pName, format);
        }
    }

    public static int Command(IntPtr ctx, params string[] args)
    {
        var handles = new GCHandle[args.Length];
        var ptrs = stackalloc byte*[args.Length + 1];
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                var utf8 = ToUtf8(args[i]);
                handles[i] = GCHandle.Alloc(utf8, GCHandleType.Pinned);
                ptrs[i] = (byte*)handles[i].AddrOfPinnedObject();
            }
            ptrs[args.Length] = null;
            return mpv_command(ctx, ptrs);
        }
        finally
        {
            for (int i = 0; i < handles.Length; i++)
            {
                if (handles[i].IsAllocated) handles[i].Free();
            }
        }
    }

    public static int CommandAsync(IntPtr ctx, ulong userdata, params string[] args)
    {
        var handles = new GCHandle[args.Length];
        var ptrs = stackalloc byte*[args.Length + 1];
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                var utf8 = ToUtf8(args[i]);
                handles[i] = GCHandle.Alloc(utf8, GCHandleType.Pinned);
                ptrs[i] = (byte*)handles[i].AddrOfPinnedObject();
            }
            ptrs[args.Length] = null;
            return mpv_command_async(ctx, userdata, ptrs);
        }
        finally
        {
            for (int i = 0; i < handles.Length; i++)
            {
                if (handles[i].IsAllocated) handles[i].Free();
            }
        }
    }

    public static int RequestLogMessages(IntPtr ctx, string minLevel)
    {
        var bytes = ToUtf8(minLevel);
        fixed (byte* p = bytes)
        {
            return mpv_request_log_messages(ctx, p);
        }
    }
}

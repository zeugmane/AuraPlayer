using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;
using WinRT;

namespace AuraPlayer.Interop;

[StructLayout(LayoutKind.Sequential)]
public struct DxgiMatrix3x2F
{
    public float M11;
    public float M12;
    public float M21;
    public float M22;
    public float M31;
    public float M32;
}

public static unsafe class SwapChainInterop
{
    // WinUI 3 Microsoft.UI.Xaml.Controls.SwapChainPanel native interface IID
    private static readonly Guid IidSwapChainPanelNative = new("63aad0b8-7c24-40ff-85a8-640d944cc325");

    // IDXGISwapChain2 IID (for SetMatrixTransform DPI correction)
    private static readonly Guid IidIdxgiSwapChain2 = new("a8be2ac4-199f-4946-b331-79599fb98de7");

    /// <summary>
    /// Attaches a raw IDXGISwapChain* pointer (from mpv's display-swapchain property)
    /// directly to a WinUI 3 SwapChainPanel via ISwapChainPanelNative::SetSwapChain.
    /// Must be called on the UI thread.
    /// </summary>
    public static int AttachSwapChain(SwapChainPanel panel, IntPtr swapChainPtr)
    {
        if (panel is not IWinRTObject winRtObj)
            return unchecked((int)0x80004002); // E_NOINTERFACE

        IntPtr panelUnk = winRtObj.NativeObject.ThisPtr;
        if (panelUnk == IntPtr.Zero)
            return unchecked((int)0x80004003); // E_POINTER

        Guid iid = IidSwapChainPanelNative;
        int hr = Marshal.QueryInterface(panelUnk, ref iid, out IntPtr nativePanelPtr);
        if (hr < 0 || nativePanelPtr == IntPtr.Zero)
            return hr;

        try
        {
            // IUnknown has 3 methods (slots 0, 1, 2); SetSwapChain is slot 3
            void** vtable = *(void***)nativePanelPtr;
            var setSwapChain = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtable[3];
            return setSwapChain(nativePanelPtr, swapChainPtr);
        }
        finally
        {
            Marshal.Release(nativePanelPtr);
        }
    }

    /// <summary>
    /// Applies an inverse DPI scale matrix to an IDXGISwapChain2 so physical-pixel
    /// composition swapchains map 1:1 onto HiDPI WinUI 3 SwapChainPanels.
    /// </summary>
    public static int ApplyCompositionScale(IntPtr swapChainPtr, float compositionScaleX, float compositionScaleY)
    {
        if (swapChainPtr == IntPtr.Zero)
            return 0;

        float sx = compositionScaleX > 0.01f ? compositionScaleX : 1.0f;
        float sy = compositionScaleY > 0.01f ? compositionScaleY : 1.0f;

        Guid iid = IidIdxgiSwapChain2;
        int hr = Marshal.QueryInterface(swapChainPtr, ref iid, out IntPtr sc2Ptr);
        if (hr < 0 || sc2Ptr == IntPtr.Zero)
            return hr;

        try
        {
            // IDXGISwapChain2::SetMatrixTransform vtable slot:
            // IUnknown (0..2)
            // IDXGIObject (3..6): SetPrivateData, SetPrivateDataInterface, GetPrivateData, GetParent
            // IDXGIDeviceSubObject (7): GetDevice
            // IDXGISwapChain (8..17): Present, GetBuffer, SetFullscreenState, GetFullscreenState, GetDesc,
            //   ResizeBuffers, ResizeTarget, GetContainingOutput, GetFrameStatistics, GetLastPresentCount
            // IDXGISwapChain1 (18..28): GetDesc1, GetFullscreenDesc, GetHwnd, GetCoreWindow, Present1,
            //   IsTemporaryMonoSupported, GetRestrictToOutput, SetBackgroundColor, GetBackgroundColor,
            //   SetRotation, GetRotation
            // IDXGISwapChain2 (29..34): SetSourceSize(29), GetSourceSize(30), SetMaximumFrameLatency(31),
            //   GetMaximumFrameLatency(32), GetFrameLatencyWaitableObject(33), SetMatrixTransform(34)
            var matrix = new DxgiMatrix3x2F
            {
                M11 = 1.0f / sx,
                M12 = 0f,
                M21 = 0f,
                M22 = 1.0f / sy,
                M31 = 0f,
                M32 = 0f
            };

            void** vtable = *(void***)sc2Ptr;
            var setMatrix = (delegate* unmanaged[Stdcall]<IntPtr, DxgiMatrix3x2F*, int>)vtable[34];
            return setMatrix(sc2Ptr, &matrix);
        }
        finally
        {
            Marshal.Release(sc2Ptr);
        }
    }
}

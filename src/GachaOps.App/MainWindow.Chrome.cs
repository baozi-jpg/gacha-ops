using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace GachaOps.App;

public partial class MainWindow
{
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        const int extendedWindowStyle = -20;
        const int dialogModalFrame = 0x0001;
        const uint setIcon = 0x0080;
        const int smallIcon = 0;
        const int largeIcon = 1;
        const uint noSize = 0x0001;
        const uint noMove = 0x0002;
        const uint noZOrder = 0x0004;
        const uint noActivate = 0x0010;
        const uint frameChanged = 0x0020;

        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongW(handle, extendedWindowStyle);
        SetWindowLongW(handle, extendedWindowStyle, style | dialogModalFrame);
        // Windows can fall back to the large icon when the small icon is cleared.
        SendMessageW(handle, setIcon, smallIcon, 0);
        SendMessageW(handle, setIcon, largeIcon, 0);
        SetWindowPos(handle, 0, 0, 0, 0, 0, noSize | noMove | noZOrder | noActivate | frameChanged);
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint window, int index);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int SetWindowLongW(nint window, int index, int value);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
}

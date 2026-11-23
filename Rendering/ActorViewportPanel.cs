using System.Runtime.InteropServices;

namespace Sm64DecompLevelViewer.Rendering;

// A native child surface keeps the existing OpenGL renderer and its context on their owner thread.
internal sealed class ActorViewportPanel : System.Windows.Forms.Panel
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetParent(nint child, nint parent);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(nint window, int index, int value);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern nint GetParent(nint window);

    public static void Attach(nint window, nint parent, int width, int height)
    {
        SetWindowLong(window, -16, 0x50000000 | 0x04000000 | 0x02000000); // child, visible, clip siblings/children
        SetParent(window, parent);
        if (GetParent(window) != parent)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Unable to embed the actor preview. Try the separate 3D view.");
        SetWindowPos(window, 0, 0, 0, Math.Max(1, width), Math.Max(1, height), 0x0024);
    }

    public static void ResizeChild(nint window, int width, int height) =>
        SetWindowPos(window, 0, 0, 0, Math.Max(1, width), Math.Max(1, height), 0x0014);
}

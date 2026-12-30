using System.Runtime.InteropServices;

namespace MQVirtualDesktop;

static partial class VirtualWorkspace
{
    // 仅用于已验证构建的自建窗口。只修改当前窗口的固定状态，不固定应用。
    [ComImport, Guid("372E1D3B-38D3-42E4-A15B-8AB2B178F513"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IView { }

    [ComImport, Guid("1841C6D7-4F9D-42C0-AF41-8747538F10E5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IViews
    {
        void _VtblGap1_3();
        IView ForWindow(nint handle);
    }

    [ComImport, Guid("4CE81583-1E4C-4632-A621-07A53543148F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPins
    {
        void _VtblGap1_3();
        [return: MarshalAs(UnmanagedType.Bool)] bool Pinned(IView window);
        void Pin(IView window);
        void Unpin(IView window);
    }

    internal static void PinFixture(Form form)
    {
        if (!Common.Testing || !Common.State.StartRotation || !Supported ||
            !Agent.InAgentSession() || Form.FromHandle(form.Handle) != form) throw Failed();
        var shell = (IShell)Activator.CreateInstance(Type.GetTypeFromCLSID(new("C2F03A33-21F5-47FA-B4BB-156362A2F239"), true)!)!;
        var views = (IViews)shell.QueryService(typeof(IViews).GUID, typeof(IViews).GUID);
        var service = (IPins)shell.QueryService(new Guid("B5A399E7-1C87-46B8-88E9-FC5747B171BD"), typeof(IPins).GUID);
        var view = views.ForWindow(form.Handle);
        if (service.Pinned(view)) throw Failed();
        var reset = new System.Windows.Forms.Timer { Interval = 2200 };
        bool pinned = false;
        reset.Tick += (_, _) =>
        {
            reset.Dispose();
            try
            {
                service.Unpin(view);
                form.Text = pinned && !service.Pinned(view) ? "MQVD unpinned" : "MQVD failed";
            }
            catch { form.Text = "MQVD failed"; }
        };
        reset.Start();
        service.Pin(view);
        pinned = service.Pinned(view);
    }
}

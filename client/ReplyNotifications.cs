using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ClaudeTailDesk;

public partial class MainWindow
{
    const uint FLASHW_STOP=0, FLASHW_TRAY=2, FLASHW_TIMERNOFG=12;
    [StructLayout(LayoutKind.Sequential)]
    struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags,uCount,dwTimeout;
    }
    [DllImport("user32.dll")]
    static extern bool FlashWindowEx(ref FLASHWINFO info);

    bool flashing,hasDeliverySnapshot;
    bool IsWindowForeground()=>testing?fakeForeground:IsActive&&WindowState!=WindowState.Minimized;

    void SetFlash(bool enable)
    {
        if(flashing==enable)return;
        flashing=enable;
        uint flags=enable?FLASHW_TRAY|FLASHW_TIMERNOFG:FLASHW_STOP;
        if(testing){
            fakeFlashFlags=flags;
            if(enable)fakeFlashStarts++;
            return;
        }
        var info=new FLASHWINFO{cbSize=(uint)Marshal.SizeOf<FLASHWINFO>(),hwnd=new WindowInteropHelper(this).Handle,
            dwFlags=flags,uCount=0,dwTimeout=0};
        FlashWindowEx(ref info);
    }
    void Remind(bool waiting=false)
    {
        if(closed||!prefs.NotifyOnReply||IsWindowForeground())return;
        // Receipt, appended rows and list status may all arrive in the same poll.
        if(!flashing||waiting||chosen?.State!="waiting")Title=(waiting?"● 待确认 · ":"● 新回复 · ")+BaseTitle;
        SetFlash(true);
    }
    void ClearReminder()
    {
        SetFlash(false);
        Title=BaseTitle;
    }
    void ReplyReminderClick(object sender,RoutedEventArgs e)
    {
        bool enabled=ReplyReminder.IsChecked;
        bool saved=prefs.SetNotifyOnReply(enabled);
        if(!enabled)ClearReminder();
        Notify((enabled?"已开启后台回复提醒":"已关闭后台回复提醒")+(saved?"":"，仅本次有效"));
    }
}

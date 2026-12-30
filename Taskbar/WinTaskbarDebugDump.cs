using System;
using System.Diagnostics;
using Interop.UIAutomationClient;
using Windows.Graphics;


namespace FluentTaskbarKit.Taskbar
{
    // the taskbar dump:
    // a developer tool for the taskbar detection
    public static class WinTaskbarDebugDump
    {
        // === constants ===

        // how much of the UIA tree the dump prints
        private const int MaxTreeDepth = 5;
        private const int MaxChildrenPerElement = 40;


        // === public api ===

        // the taskbars, their UIA element insets and the fullscreen state to the Debug output
        public static void Dump()
        {
            Debug.WriteLine("========== WinTaskbarService Dump ==========");

            var taskbars = WinTaskbarService.Instance.DiscoverNow();
            Debug.WriteLine($"Taskbars found: {taskbars.Count}");

            foreach (var taskbar in taskbars)
            {
                Debug.WriteLine($"--- Taskbar hwnd=0x{taskbar.Hwnd:X} ---");
                Debug.WriteLine(
                    $"  GetWindowRect: X={taskbar.Rect.X} Y={taskbar.Rect.Y} W={taskbar.Rect.Width} H={taskbar.Rect.Height}");
                Debug.WriteLine(
                    $"  Edge={taskbar.Edge} | Dpi={taskbar.Dpi} | IsAutoHide={taskbar.IsAutoHide} | Monitor=0x{taskbar.Monitor:X}");

                var uia = WinTaskbarUiaProbe.Instance.Probe(taskbar.Hwnd);
                if (uia == null)
                {
                    Debug.WriteLine("  UIA: root element unreachable");
                    continue;
                }

                Debug.WriteLine("  UIA: root element reached");
                DumpUiaElement("Frame", uia.Frame, taskbar.Rect);
                DumpUiaElement("Tray", uia.Tray, taskbar.Rect);
                DumpUiaElement("WidgetsButton", uia.WidgetsButton, taskbar.Rect);

                if (uia.Frame == null && uia.Tray == null && uia.WidgetsButton == null)
                {
                    DumpTaskbarTree(taskbar.Hwnd);
                }
            }

            Debug.WriteLine("--- WinShellStateWatcher ---");
            Debug.WriteLine($"IsFullscreenAppActive={WinShellStateWatcher.Instance.IsFullscreenAppActive()}");

            Debug.WriteLine("========== End Dump ==========");
        }


        // === private helpers ===

        // one UIA element: class, id, rect, and its insets from the taskbar rect
        private static void DumpUiaElement(string label, WinTaskbarUiaElement? element, RectInt32 taskbarRect)
        {
            if (element == null)
            {
                Debug.WriteLine($"  UIA {label}: not found");
                return;
            }

            var rect = element.BoundingRectangle;
            int leftInset = rect.X - taskbarRect.X;
            int topInset = rect.Y - taskbarRect.Y;
            int rightInset = (taskbarRect.X + taskbarRect.Width) - (rect.X + rect.Width);
            int bottomInset = (taskbarRect.Y + taskbarRect.Height) - (rect.Y + rect.Height);

            Debug.WriteLine($"  UIA {label}: ClassName='{element.ClassName}' AutomationId='{element.AutomationId}'");
            Debug.WriteLine($"    Rect: X={rect.X} Y={rect.Y} W={rect.Width} H={rect.Height}");
            Debug.WriteLine(
                $"    Inset vs GetWindowRect: Left={leftInset} Top={topInset} Right={rightInset} Bottom={bottomInset}");
        }

        // the raw UIA tree of a taskbar, for when none of the known elements was found
        private static void DumpTaskbarTree(IntPtr taskbarHwnd)
        {
            Debug.WriteLine("  --- raw UIA tree (ClassName / AutomationId / Name), up to 5 levels ---");

            try
            {
                var automation = new CUIAutomation8();
                var root = automation.ElementFromHandle(taskbarHwnd);
                if (root == null)
                {
                    Debug.WriteLine("  (root element unreachable)");
                    return;
                }

                DumpElementRecursive(automation, root, depth: 0, maxDepth: MaxTreeDepth);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"  (tree dump failed: {ex.Message})");
            }
        }

        // one element and its children, at most MaxChildrenPerElement of them, down to maxDepth
        private static void DumpElementRecursive(IUIAutomation2 automation, IUIAutomationElement element, int depth, int maxDepth)
        {
            string indent = new string(' ', 2 + depth * 2);
            Debug.WriteLine(
                $"  {indent}ClassName='{element.CurrentClassName}' AutomationId='{element.CurrentAutomationId}' Name='{element.CurrentName}'");

            if (depth >= maxDepth) return;

            var children = element.FindAll(TreeScope.TreeScope_Children, automation.CreateTrueCondition());
            int count = Math.Min(children.Length, MaxChildrenPerElement);
            for (int i = 0; i < count; i++)
            {
                DumpElementRecursive(automation, children.GetElement(i), depth + 1, maxDepth);
            }
        }
    }
}

// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
using System;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    public sealed partial class SessionEngine : IDisposable
    {
        void DropBridge()
        {
            // 2026-10-16 用户第 6 条：老师在最后一面结束课件时，WPS 可能直接把文档关掉、指针当场失效。
            // 先前的分支直接 return，这堂课就没收尾（台账里停在倒数第二页，下一节课看着像"没记录"）。
            // 丢指针之前先把会话记完。
            if (showing && current != null)
            {
                try { EndSession(lastSlide); } catch (Exception __ex) { AppLog.Catch("ppt", "SessionEngine.Bridge", __ex, LogLevel.Debug); }
            }
            var b = bridge;
            bridge = null;
            if (b != null) { try { b.Dispose(); } catch (Exception __ex) { AppLog.Catch("ppt", "SessionEngine.Bridge", __ex, LogLevel.Debug); } }
        }
    }
}

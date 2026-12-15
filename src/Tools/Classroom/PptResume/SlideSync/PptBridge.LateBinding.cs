// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
using System;
using System.Reflection;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    public sealed partial class PptBridge : IDisposable
    {
        // ------------------------------------------------------------------ late binding

        internal static object? P(object? target, string name)
        {
            if (target == null) return null;
            try { return target.GetType().InvokeMember(name, System.Reflection.BindingFlags.GetProperty, null, target, null); }
            catch { return null; }
        }

        internal static object? PIndex(object? target, string name, object? index)
        {
            if (target == null) return null;
            try
            {
                return target.GetType().InvokeMember(name, System.Reflection.BindingFlags.GetProperty, null, target, new object?[] { index });
            }
            catch { return null; }
        }

        internal static int? AsInt(object? v)
        {
            if (v == null) return null;
            try { return Convert.ToInt32(v); } catch { return null; }
        }

        static object? Call(object? target, string name, params object?[] args)
        {
            if (target == null) return null;
            try
            {
                return target.GetType().InvokeMember(name, System.Reflection.BindingFlags.InvokeMethod, null, target, args);
            }
            catch { return null; }
        }

        /// <summary>Latest error from a COM call, for the diagnostics pane.</summary>
        public string? LastError { get; private set; }

        object? TryCall(object? target, string name, params object?[] args)
        {
            if (target == null) return null;
            try
            {
                return target.GetType().InvokeMember(name, System.Reflection.BindingFlags.InvokeMethod, null, target, args);
            }
            catch (Exception ex)
            {
                var inner = ex.InnerException ?? ex;
                LastError = name + ": " + inner.GetType().Name + " " + inner.Message;
                return null;
            }
        }

    }
}

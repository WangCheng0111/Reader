using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace Reader.Services
{
    internal static class OleDropTarget
    {
        [DllImport("ole32.dll")]
        private static extern int RegisterDragDrop(IntPtr hwnd, IOleDropTarget target);

        public static int Register(IntPtr hwnd, IOleDropTarget target)
        {
            return hwnd == IntPtr.Zero ? -1 : RegisterDragDrop(hwnd, target);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINTL
    {
        public int x;
        public int y;
    }

    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IOleDropTarget
    {
        [PreserveSig] int DragEnter([MarshalAs(UnmanagedType.Interface)] object dataObject, uint keyState, POINTL pt, ref uint effect);
        [PreserveSig] int DragOver(uint keyState, POINTL pt, ref uint effect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int Drop([MarshalAs(UnmanagedType.Interface)] object dataObject, uint keyState, POINTL pt, ref uint effect);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    internal sealed class NoDropOleTarget : IOleDropTarget
    {
        public int DragEnter(object dataObject, uint keyState, POINTL pt, ref uint effect) { effect = 0; return 0; }
        public int DragOver(uint keyState, POINTL pt, ref uint effect) { effect = 0; return 0; }
        public int DragLeave() => 0;
        public int Drop(object dataObject, uint keyState, POINTL pt, ref uint effect) { effect = 0; return 0; }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    internal sealed class ContentFileDropTarget : IOleDropTarget
    {
        private const uint DropEffectCopy = 1;
        private const short CfHdrop = 15;
        private readonly IntPtr _targetHwnd;
        private readonly Action<IReadOnlyList<string>>? _filesDropped;
        private string[]? _droppedFiles;
        private bool _acceptDrop;
        private IDropTargetHelper? _dropHelper;

        public ContentFileDropTarget(IntPtr targetHwnd, Action<IReadOnlyList<string>>? filesDropped = null)
        {
            _targetHwnd = targetHwnd;
            _filesDropped = filesDropped;
        }

        public int DragEnter(object dataObject, uint keyState, POINTL pt, ref uint effect)
        {
            var files = Array.Empty<string>();
            _acceptDrop = (effect & DropEffectCopy) != 0 && TryGetSupportedFiles(dataObject, out files);
            _droppedFiles = _acceptDrop ? files : null;
            if (_acceptDrop)
            {
                var point = new POINT { x = pt.x, y = pt.y };
                EnsureDropHelper()?.DragEnter(_targetHwnd, dataObject, ref point, DropEffectCopy);
            }

            effect = _acceptDrop ? DropEffectCopy : 0;
            return 0;
        }

        public int DragOver(uint keyState, POINTL pt, ref uint effect)
        {
            if (_acceptDrop)
            {
                var point = new POINT { x = pt.x, y = pt.y };
                _dropHelper?.DragOver(ref point, DropEffectCopy);
            }

            effect = _acceptDrop ? DropEffectCopy : 0;
            return 0;
        }

        public int DragLeave()
        {
            if (_acceptDrop)
            {
                _dropHelper?.DragLeave();
            }

            _acceptDrop = false;
            _droppedFiles = null;
            return 0;
        }

        public int Drop(object dataObject, uint keyState, POINTL pt, ref uint effect)
        {
            var files = _acceptDrop ? _droppedFiles : null;
            if (_acceptDrop)
            {
                var point = new POINT { x = pt.x, y = pt.y };
                _dropHelper?.Drop(dataObject, ref point, DropEffectCopy);
            }

            _acceptDrop = false;
            _droppedFiles = null;

            if (files is { Length: > 0 })
            {
                effect = DropEffectCopy;
                _filesDropped?.Invoke(files);
            }
            else
            {
                effect = 0;
            }

            return 0;
        }

        private IDropTargetHelper? EnsureDropHelper()
        {
            if (_dropHelper == null)
            {
                try
                {
                    _dropHelper = (IDropTargetHelper)new DragDropHelper();
                }
                catch
                {
                }
            }

            return _dropHelper;
        }

        private static bool TryGetSupportedFiles(object? dataObject, out string[] files)
        {
            files = Array.Empty<string>();
            if (dataObject is not IDataObject data)
            {
                return false;
            }

            var format = new FORMATETC
            {
                cfFormat = CfHdrop,
                dwAspect = DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = TYMED.TYMED_HGLOBAL
            };

            try
            {
                data.GetData(ref format, out STGMEDIUM medium);
                try
                {
                    if (medium.unionmember == IntPtr.Zero)
                    {
                        return false;
                    }

                    var count = DragQueryFileW(medium.unionmember, uint.MaxValue, null, 0);
                    if (count == 0)
                    {
                        return false;
                    }

                    var result = new List<string>((int)count);
                    for (uint i = 0; i < count; i++)
                    {
                        var length = DragQueryFileW(medium.unionmember, i, null, 0);
                        if (length == 0)
                        {
                            return false;
                        }

                        var buffer = new StringBuilder((int)length + 1);
                        if (DragQueryFileW(medium.unionmember, i, buffer, (uint)buffer.Capacity) == 0)
                        {
                            return false;
                        }

                        var path = buffer.ToString();
                        if (Directory.Exists(path))
                        {
                            return false;
                        }

                        var extension = Path.GetExtension(path);
                        if (!extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) &&
                            !extension.Equals(".epub", StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }

                        result.Add(path);
                    }

                    files = result.ToArray();
                    return files.Length > 0;
                }
                finally
                {
                    ReleaseStgMedium(ref medium);
                }
            }
            catch
            {
                return false;
            }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern uint DragQueryFileW(IntPtr hDrop, uint iFile, StringBuilder? lpszFile, uint cch);

        [DllImport("ole32.dll")]
        private static extern void ReleaseStgMedium(ref STGMEDIUM pmedium);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [ComImport, Guid("4657278A-411B-11D2-839A-00C04FD918D0")]
        private class DragDropHelper
        {
        }

        [ComImport, Guid("4657278B-411B-11D2-839A-00C04FD918D0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDropTargetHelper
        {
            [PreserveSig] int DragEnter(IntPtr hwndTarget, [MarshalAs(UnmanagedType.Interface)] object dataObject, ref POINT pt, uint effect);
            [PreserveSig] int DragLeave();
            [PreserveSig] int DragOver(ref POINT pt, uint effect);
            [PreserveSig] int Drop([MarshalAs(UnmanagedType.Interface)] object dataObject, ref POINT pt, uint effect);
            [PreserveSig] int Show([MarshalAs(UnmanagedType.Bool)] bool show);
        }
    }
}

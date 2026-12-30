using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace QuadExplorer.Interop;

/// <summary>
/// Windows 탐색기와 호환되는 파일 클립보드/드래그 데이터.
/// FileDrop(CF_HDROP) + "Preferred DropEffect"(복사 5 = COPY|LINK, 잘라내기 2 = MOVE).
/// </summary>
internal static class ClipboardHelper
{
    public const string PreferredDropEffect = "Preferred DropEffect";
    private const int DropEffectCopy = 5;
    private const int DropEffectMove = 2;

    public static DataObject CreateFileData(IEnumerable<string> paths, bool cut)
    {
        var list = new StringCollection();
        foreach (string p in paths) list.Add(p);
        var data = new DataObject();
        data.SetFileDropList(list);
        var effect = new MemoryStream(BitConverter.GetBytes(cut ? DropEffectMove : DropEffectCopy));
        data.SetData(PreferredDropEffect, effect);
        return data;
    }

    public static bool SetFiles(IEnumerable<string> paths, bool cut)
    {
        DataObject data = CreateFileData(paths, cut);
        return Retry(() => Clipboard.SetDataObject(data, true));
    }

    public static bool TrySetText(string text)
    {
        return Retry(() => Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, text), true));
    }

    public static void Clear()
    {
        Retry(Clipboard.Clear);
    }

    public static bool HasFiles()
    {
        bool has = false;
        Retry(() => has = Clipboard.ContainsFileDropList());
        return has;
    }

    /// <summary>클립보드의 파일 목록과 이동(잘라내기) 여부.</summary>
    public static bool TryGetFiles(out string[] files, out bool isMove)
    {
        string[] result = Array.Empty<string>();
        bool move = false;
        bool ok = Retry(() =>
        {
            IDataObject? data = Clipboard.GetDataObject();
            if (data == null) return;
            (result, move) = ReadFileData(data, null);
        });
        files = result;
        isMove = move;
        return ok && files.Length > 0;
    }

    /// <summary>데이터 객체에서 파일 목록과 Preferred DropEffect(이동 여부)를 읽는다.</summary>
    public static (string[] files, bool move) ReadFileData(IDataObject data, bool? defaultMove)
    {
        string[] files = GetFileDrop(data);
        bool move = defaultMove ?? false;
        try
        {
            if (data.GetDataPresent(PreferredDropEffect))
            {
                object? o = data.GetData(PreferredDropEffect);
                int effect = o switch
                {
                    MemoryStream ms when ms.Length >= 4 => BitConverter.ToInt32(ms.ToArray(), 0),
                    byte[] b when b.Length >= 4 => BitConverter.ToInt32(b, 0),
                    _ => -1,
                };
                if (effect >= 0) move = (effect & DropEffectMove) != 0 && (effect & 1) == 0;
            }
        }
        catch (Exception)
        {
        }
        return (files, move);
    }

    /// <summary>
    /// FileDrop(CF_HDROP) 경로 목록. WPF의 변환은 경로를 MAX_PATH(260자)에서 잘라 버리므로 먼저 DragQueryFileW로
    /// 길이를 물어 직접 읽고, 안 되면 WPF 방식으로 읽는다.
    /// </summary>
    public static string[] GetFileDrop(IDataObject data)
    {
        try
        {
            string[]? native = ReadHDropNative(data);
            if (native != null && native.Length > 0) return native;
        }
        catch (Exception)
        {
        }
        try
        {
            if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] arr)
                return arr.Where(f => !string.IsNullOrWhiteSpace(f)).ToArray();
        }
        catch (Exception)
        {
        }
        return Array.Empty<string>();
    }

    private static string[]? ReadHDropNative(object data)
    {
        if (!OperatingSystem.IsWindows() || data is not System.Runtime.InteropServices.ComTypes.IDataObject com) return null;
        var fmt = new System.Runtime.InteropServices.ComTypes.FORMATETC
        {
            cfFormat = 15, // CF_HDROP
            ptd = IntPtr.Zero,
            dwAspect = System.Runtime.InteropServices.ComTypes.DVASPECT.DVASPECT_CONTENT,
            lindex = -1,
            tymed = System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL,
        };
        if (com.QueryGetData(ref fmt) != 0) return null;
        com.GetData(ref fmt, out System.Runtime.InteropServices.ComTypes.STGMEDIUM medium);
        try
        {
            IntPtr hdrop = medium.unionmember;
            if (hdrop == IntPtr.Zero) return null;
            uint count = DragQueryFileW(hdrop, 0xFFFFFFFF, null, 0);
            var list = new System.Collections.Generic.List<string>((int)Math.Min(count, 100000));
            for (uint i = 0; i < count; i++)
            {
                uint len = DragQueryFileW(hdrop, i, null, 0);
                if (len == 0) continue;
                var sb = new System.Text.StringBuilder((int)len + 1);
                DragQueryFileW(hdrop, i, sb, len + 1);
                string p = sb.ToString();
                if (!string.IsNullOrWhiteSpace(p)) list.Add(p);
            }
            return list.ToArray();
        }
        finally
        {
            ReleaseStgMedium(ref medium);
        }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint DragQueryFileW(IntPtr hDrop, uint iFile, System.Text.StringBuilder? lpszFile, uint cch);

    [System.Runtime.InteropServices.DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref System.Runtime.InteropServices.ComTypes.STGMEDIUM pmedium);

    private static bool Retry(Action action)
    {
        for (int i = 0; i < 5; i++)
        {
            try
            {
                action();
                return true;
            }
            catch (ExternalException)
            {
                Thread.Sleep(40);
            }
            catch (Exception)
            {
                return false;
            }
        }
        return false;
    }
}

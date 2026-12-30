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
        string[] files = Array.Empty<string>();
        if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] arr)
            files = arr.Where(f => !string.IsNullOrWhiteSpace(f)).ToArray();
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

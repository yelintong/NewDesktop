using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace NewDesktop.Shell.DragDrop;

/// <summary>
/// 原生拖放数据对象：只暴露 CF_HDROP、Preferred DropEffect 和 DropDescription。
/// 目标（资源管理器或本应用）通过 SetData 把提示条文案写回来，系统拖影窗口会实时读取。
/// </summary>
[ComVisible(true)]
internal sealed class DesktopDataObject : IDataObject
{
    public static readonly short FormatFileDrop = Ole32.CF_HDROP;
    public static readonly short FormatPreferredEffect = (short)Ole32.RegisterClipboardFormat("Preferred DropEffect");
    public static readonly short FormatDropDescription = (short)Ole32.RegisterClipboardFormat("DropDescription");
    public static readonly short FormatInternalMarker = (short)Ole32.RegisterClipboardFormat("NewDesktop.InternalDrag");

    private readonly string[] _paths;
    private uint _preferredEffect;
    private Ole32.DROPDESCRIPTION _description;
    private bool _hasDescription;

    public DesktopDataObject(IEnumerable<string> paths, uint allowedEffects)
    {
        _paths = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _preferredEffect = allowedEffects;
    }

    public IReadOnlyList<string> Paths => _paths;

    public void SetDescription(Ole32.DROPDESCRIPTION description)
    {
        _description = description;
        _hasDescription = true;
    }

    public void ClearDescription()
    {
        _description = new Ole32.DROPDESCRIPTION
        {
            type = Ole32.DROPIMAGETYPE.NONE,
            szMessage = string.Empty,
            szInsert = string.Empty,
        };
        _hasDescription = true;
    }

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = default;

        if (format.cfFormat == FormatFileDrop)
        {
            medium = CreateFileDrop(_paths);
            return;
        }

        if (format.cfFormat == FormatPreferredEffect)
        {
            medium = CreateDword(_preferredEffect);
            return;
        }

        if (format.cfFormat == FormatInternalMarker)
        {
            medium = CreateDword(1);
            return;
        }

        if (format.cfFormat == FormatDropDescription && _hasDescription)
        {
            medium = CreateDescription(_description);
            return;
        }

        throw new COMException("FORMATETC not supported", Ole32.DV_E_FORMATETC);
    }

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium)
        => throw new COMException("GetDataHere not supported", Ole32.DV_E_FORMATETC);

    public int QueryGetData(ref FORMATETC format)
    {
        if (format.cfFormat == FormatFileDrop) return Ole32.S_OK;
        if (format.cfFormat == FormatPreferredEffect) return Ole32.S_OK;
        if (format.cfFormat == FormatInternalMarker) return Ole32.S_OK;
        if (format.cfFormat == FormatDropDescription) return _hasDescription ? Ole32.S_OK : Ole32.DV_E_FORMATETC;
        return Ole32.DV_E_FORMATETC;
    }

    public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
    {
        formatOut = formatIn;
        return Ole32.S_FALSE;
    }

    public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release)
    {
        try
        {
            if (formatIn.cfFormat == FormatDropDescription && medium.unionmember != IntPtr.Zero)
            {
                var ptr = Ole32.GlobalLock(medium.unionmember);
                if (ptr != IntPtr.Zero)
                {
                    try
                    {
                        _description = Marshal.PtrToStructure<Ole32.DROPDESCRIPTION>(ptr);
                        _hasDescription = true;
                    }
                    finally
                    {
                        Ole32.GlobalUnlock(medium.unionmember);
                    }
                }
            }
            else if (formatIn.cfFormat == FormatPreferredEffect && medium.unionmember != IntPtr.Zero)
            {
                var ptr = Ole32.GlobalLock(medium.unionmember);
                if (ptr != IntPtr.Zero)
                {
                    try { _preferredEffect = (uint)Marshal.ReadInt32(ptr); }
                    finally { Ole32.GlobalUnlock(medium.unionmember); }
                }
            }
        }
        catch
        {
            // 目标写回失败不影响拖动本身。
        }
        finally
        {
            if (release) Ole32.ReleaseStgMedium(ref medium);
        }
    }

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        if (direction != DATADIR.DATADIR_GET) throw new COMException("Only DATADIR_GET", Ole32.E_NOTIMPL);
        return new FormatEnumerator(new[]
        {
            NewFormat(FormatFileDrop),
            NewFormat(FormatPreferredEffect),
            NewFormat(FormatDropDescription),
            NewFormat(FormatInternalMarker),
        });
    }

    public int DAdvise(ref FORMATETC pFormatetc, ADVF advf, IAdviseSink adviseSink, out int connection)
    {
        connection = 0;
        return Ole32.OLE_E_ADVISENOTSUPPORTED;
    }

    public void DUnadvise(int connection) { }

    public int EnumDAdvise(out IEnumSTATDATA enumAdvise)
    {
        enumAdvise = null!;
        return Ole32.OLE_E_ADVISENOTSUPPORTED;
    }

    private static FORMATETC NewFormat(short cf) => new()
    {
        cfFormat = cf,
        dwAspect = DVASPECT.DVASPECT_CONTENT,
        lindex = -1,
        tymed = TYMED.TYMED_HGLOBAL,
        ptd = IntPtr.Zero,
    };

    private static STGMEDIUM CreateDword(uint value)
    {
        var handle = Ole32.AllocHGlobal(4);
        var ptr = Ole32.GlobalLock(handle);
        try { Marshal.WriteInt32(ptr, (int)value); }
        finally { Ole32.GlobalUnlock(handle); }
        return Ole32.CreateHGlobalMedium(handle);
    }

    private static STGMEDIUM CreateDescription(Ole32.DROPDESCRIPTION description)
    {
        var size = Marshal.SizeOf<Ole32.DROPDESCRIPTION>();
        var handle = Ole32.AllocHGlobal(size);
        var ptr = Ole32.GlobalLock(handle);
        try { Marshal.StructureToPtr(description, ptr, false); }
        finally { Ole32.GlobalUnlock(handle); }
        return Ole32.CreateHGlobalMedium(handle);
    }

    private static STGMEDIUM CreateFileDrop(string[] paths)
    {
        // DROPFILES + 双 \0 结尾的宽字符路径列表
        var headerSize = Marshal.SizeOf<Ole32.DROPFILES>();
        var charCount = paths.Sum(p => p.Length + 1) + 1;
        var bytes = headerSize + charCount * 2;
        var handle = Ole32.AllocHGlobal(bytes);
        var ptr = Ole32.GlobalLock(handle);

        try
        {
            var header = new Ole32.DROPFILES
            {
                pFiles = (uint)headerSize,
                pt = new Ole32.POINT(0, 0),
                fNC = 0,
                fWide = 1,
            };

            Marshal.StructureToPtr(header, ptr, false);
            var cursor = IntPtr.Add(ptr, headerSize);
            foreach (var path in paths)
            {
                var text = path + '\0';
                Marshal.Copy(text.ToCharArray(), 0, cursor, text.Length);
                cursor = IntPtr.Add(cursor, text.Length * 2);
            }
            Marshal.WriteInt16(cursor, 0);
        }
        finally
        {
            Ole32.GlobalUnlock(handle);
        }

        return Ole32.CreateHGlobalMedium(handle);
    }
}

/// <summary>最小可用的 IEnumFORMATETC，够 OLE / 资源管理器查询格式。</summary>
[ComVisible(true)]
internal sealed class FormatEnumerator : IEnumFORMATETC
{
    private readonly FORMATETC[] _formats;
    private int _index;

    public FormatEnumerator(FORMATETC[] formats)
    {
        _formats = formats;
    }

    public void Clone(out IEnumFORMATETC newEnum)
    {
        var clone = new FormatEnumerator(_formats) { _index = _index };
        newEnum = clone;
    }

    public int Next(int celt, FORMATETC[] rgelt, int[] pceltFetched)
    {
        var fetched = 0;
        while (fetched < celt && _index < _formats.Length)
        {
            rgelt[fetched] = _formats[_index];
            fetched++;
            _index++;
        }

        if (pceltFetched != null && pceltFetched.Length > 0) pceltFetched[0] = fetched;
        return fetched == celt ? Ole32.S_OK : Ole32.S_FALSE;
    }

    public int Skip(int celt)
    {
        _index = Math.Min(_formats.Length, _index + celt);
        return _index >= _formats.Length ? Ole32.S_FALSE : Ole32.S_OK;
    }

    public int Reset()
    {
        _index = 0;
        return Ole32.S_OK;
    }
}

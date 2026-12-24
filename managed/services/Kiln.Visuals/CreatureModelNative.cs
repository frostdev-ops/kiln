// SPDX-License-Identifier: MIT
// Native interop for kiln.internal.creature_model v1 (native/core/abi/services/kiln_creature_model.h): what met a changed
// creature and what stopped its change, for CreatureModelSync's log line.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class CreatureModelNative
{
    public const string Service = "kiln.internal.creature_model";
    public const uint Version = 1;
    private const int Ok = 0;
    private const int WhyBytes = 2048;

    /// <summary>KilnCreatureModelApi v1 (16 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint, byte*, uint, int> Why;
    }

    private static Table* _table;
    private static bool _looked;

    static CreatureModelNative() => ServiceCaps.WhenFound(Service, Reset);

    public static Table* T
    {
        get
        {
            if (!_looked)
            {
                var t = Services.Get<Table>(Service, Version);
                _table = t != null && t->Header.Version >= Version && t->Header.Size >= (uint)sizeof(Table) && t->Why != null
                    ? t
                    : null;
                _looked = true;
            }
            return _table;
        }
    }

    internal static void Reset()
    {
        _table = null;
        _looked = false;
    }

    /// <summary>One line of plain English about this creature's change; null when this game can't say.</summary>
    public static string? Why(uint entity)
    {
        var t = T;
        if (t == null) return null;
        var text = stackalloc byte[WhyBytes];
        return t->Why(entity, text, WhyBytes) == Ok ? Marshal.PtrToStringUTF8((nint)text) : null;
    }
}

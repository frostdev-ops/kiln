// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>A content-ready callback's step of a joined player's world, which kiln.content spreads over several (native content.h,
/// KilnContentReadyStep): the server sends the world meanwhile, and the game reads its messages only between steps.</summary>
internal interface IContentReadyStep
{
    /// <summary>The callbacks of the joined world are still going out (false for a server world, which is never spread).</summary>
    bool Spreading { get; }
    /// <summary>Inside a callback: this call goes on where <see cref="Hold"/> stopped.</summary>
    bool Continuing { get; }
    /// <summary>Inside a callback: the step has used its time.</summary>
    bool OutOfTime { get; }
    /// <summary>Inside a callback: call me again at the next step.</summary>
    void Hold();
}

/// <summary>The native <c>kiln.internal.content.ready</c> v1.</summary>
internal sealed unsafe class NativeContentReadyStep : IContentReadyStep
{
    internal const string Service = "kiln.internal.content.ready";

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<byte> Spreading;
        public delegate* unmanaged[Cdecl]<byte> Continuing;
        public delegate* unmanaged[Cdecl]<byte> OutOfTime;
        public delegate* unmanaged[Cdecl]<void> Hold;
    }

    private readonly Table* _table;

    private NativeContentReadyStep(Table* table) => _table = table;

    /// <summary>null: this kiln.content has no such service (every callback then runs in one step).</summary>
    internal static NativeContentReadyStep? Find()
    {
        var t = (Table*)Backend.Current.Service(Service, 1);
        return t != null && t->Header.Size >= (uint)sizeof(Table) ? new NativeContentReadyStep(t) : null;
    }

    public bool Spreading => _table->Spreading() != 0;
    public bool Continuing => _table->Continuing() != 0;
    public bool OutOfTime => _table->OutOfTime() != 0;
    public void Hold() => _table->Hold();
}

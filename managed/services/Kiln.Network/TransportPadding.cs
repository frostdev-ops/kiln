// SPDX-License-Identifier: MIT
namespace Kiln;

// The game's transport pads every frame with zeros to a multiple of 4 (native/services/net/session_io.cpp), and the engine
// cuts that only from the last part of a fragmented message: a message of one frame reaches its reader with up to 3 zero
// bytes after its content. A reader that knows where its content ends asks this about what is left.
internal static class TransportPadding
{
    internal static bool Is(ReadOnlySpan<byte> rest) => rest.Length <= 3 && rest.IndexOfAnyExcept((byte)0) < 0;
}

# Example (Kiln.Example)

## Example — Template service wrapper: managed API over the native table in native/core/abi/services/kiln_example.h.
- `static Available { get; } -> bool` — True when the native service is loaded and usable on this build (capability `kiln.example`; `Capabilities.Why` says...
- `static Steps { get; } -> ulong` — Server-world steps since boot.

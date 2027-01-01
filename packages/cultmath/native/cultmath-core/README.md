# cultmath-core

Native batch math kernels for CultMath, published as a Rust `rlib`, a dynamic
library (`cdylib`), and a static library (`staticlib`) with a C ABI header at
`include/cultmath_core.h`.

## Exports

- `CultMathColor32`: `#[repr(C)]` 4-byte RGBA8 color (`r`, `g`, `b`, `a`).
- `cultmath_apollonian_voronoi_tones`: evaluates tone-mapped Voronoi batch
  samples into `out_colors`.
  - Returns `0` immediately when `count == 0` (null pointers allowed).
  - Returns `-1` when `count > 0` and any pointer is null, unaligned, overflows
    `isize::MAX`, or any input buffer overlaps `out_colors`.

## Build and Test

```powershell
cargo test --locked --manifest-path packages/cultmath/native/cultmath-core/Cargo.toml
cargo build --locked --release --manifest-path packages/cultmath/native/cultmath-core/Cargo.toml
```

## License

MIT. See `LICENSE`.

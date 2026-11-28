# Changelog

All notable changes to `Glacier.Formats` are documented here.

## v1.0.1

- Hardened Glacier Compact Columnar IPC v1 framing, bounds checking, and alignment validation.
- Added Parquet v1 RLE definition-level encoding/decoding for optional nullable columns (`FieldRepetitionType.Optional`).
- Optimized `SnappyCodec` with dynamic hash-table sizing (`stackalloc` / `ArrayPool`) and 64-bit XOR/copy hot loops.
- Canonicalized `FastLanesBitUnpacker` and hardware `Crc32c` implementations.

from __future__ import annotations

from typing import BinaryIO

DEFAULT_MAX_PAYLOAD_BYTES = 16 * 1024 * 1024


def encode_frame(payload: bytes) -> bytes:
    if len(payload) > 0xFFFFFFFF:
        raise ValueError("CultNet frames cannot exceed 4GiB")
    return len(payload).to_bytes(4, "big") + payload


def decode_frame(frame: bytes, *, max_payload_bytes: int = DEFAULT_MAX_PAYLOAD_BYTES) -> bytes:
    if max_payload_bytes <= 0:
        raise ValueError("max_payload_bytes must be positive")
    if len(frame) < 4:
        raise ValueError("CultNet frame is shorter than the 4-byte length prefix")
    length = int.from_bytes(frame[:4], "big")
    if length > max_payload_bytes:
        raise ValueError(f"CultNet frame payload length {length} exceeds maximum {max_payload_bytes} bytes")
    payload = frame[4:]
    if len(payload) != length:
        raise ValueError(f"CultNet frame declared {length} bytes but carried {len(payload)}")
    return payload


def read_frame(stream: BinaryIO, *, max_payload_bytes: int = DEFAULT_MAX_PAYLOAD_BYTES) -> bytes:
    if max_payload_bytes <= 0:
        raise ValueError("max_payload_bytes must be positive")
    prefix = _read_exact(stream, 4, eof_empty_message="No CultNet frame prefix available", partial_message="Partial CultNet frame prefix")
    length = int.from_bytes(prefix, "big")
    if length > max_payload_bytes:
        raise ValueError(f"CultNet frame payload length {length} exceeds maximum {max_payload_bytes} bytes")
    if length == 0:
        return b""
    return _read_exact(stream, length, eof_empty_message="Partial CultNet frame payload", partial_message="Partial CultNet frame payload")


def _read_exact(stream: BinaryIO, size: int, *, eof_empty_message: str, partial_message: str) -> bytes:
    chunks: list[bytes] = []
    remaining = size
    while remaining > 0:
        chunk = stream.read(remaining)
        if not chunk:
            raise EOFError(eof_empty_message if not chunks else partial_message)
        chunks.append(chunk)
        remaining -= len(chunk)
    return b"".join(chunks)


def write_frame(stream: BinaryIO, payload: bytes) -> None:
    stream.write(encode_frame(payload))

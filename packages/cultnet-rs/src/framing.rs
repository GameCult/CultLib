use anyhow::Result;
use anyhow::anyhow;

pub const FRAME_HEADER_BYTES: usize = 4;
pub const DEFAULT_MAX_FRAME_BYTES: usize = 16 * 1024 * 1024;

pub fn encode_frame(payload: &[u8]) -> Result<Vec<u8>> {
    let len: u32 = payload
        .len()
        .try_into()
        .map_err(|_| anyhow!("CultNet frame payload is too large"))?;
    let total_len = FRAME_HEADER_BYTES
        .checked_add(payload.len())
        .ok_or_else(|| anyhow!("CultNet frame total length overflows usize"))?;
    let mut frame = Vec::with_capacity(total_len);
    frame.extend_from_slice(&len.to_be_bytes());
    frame.extend_from_slice(payload);
    Ok(frame)
}

#[derive(Clone, Debug)]
pub struct LengthPrefixedMessageFramer {
    buffer: Vec<u8>,
    read_offset: usize,
    max_frame_bytes: usize,
}

impl Default for LengthPrefixedMessageFramer {
    fn default() -> Self {
        Self::with_max_frame_bytes(DEFAULT_MAX_FRAME_BYTES)
    }
}

impl LengthPrefixedMessageFramer {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn with_max_frame_bytes(max_frame_bytes: usize) -> Self {
        Self {
            buffer: Vec::new(),
            read_offset: 0,
            max_frame_bytes: max_frame_bytes.max(1),
        }
    }

    pub fn max_frame_bytes(&self) -> usize {
        self.max_frame_bytes
    }

    pub fn buffered_bytes(&self) -> usize {
        self.buffer.len().saturating_sub(self.read_offset)
    }

    fn compact_if_needed(&mut self) {
        if self.read_offset == self.buffer.len() {
            self.buffer.clear();
            self.read_offset = 0;
        } else if self.read_offset >= 64 * 1024 && self.read_offset * 2 >= self.buffer.len() {
            self.buffer.drain(0..self.read_offset);
            self.read_offset = 0;
        }
    }

    fn reset_buffer(&mut self) {
        self.buffer.clear();
        self.read_offset = 0;
    }

    pub fn push(&mut self, chunk: impl AsRef<[u8]>) -> Result<Vec<Vec<u8>>> {
        let mut remaining = chunk.as_ref();
        let mut frames = Vec::new();

        while !remaining.is_empty() || self.buffered_bytes() >= FRAME_HEADER_BYTES {
            let buffered = self.buffered_bytes();
            if buffered < FRAME_HEADER_BYTES {
                let take = remaining.len().min(FRAME_HEADER_BYTES - buffered);
                self.buffer.extend_from_slice(&remaining[..take]);
                remaining = &remaining[take..];
                if self.buffered_bytes() < FRAME_HEADER_BYTES {
                    break;
                }
            }

            let hdr = &self.buffer[self.read_offset..self.read_offset + FRAME_HEADER_BYTES];
            let payload_len = u32::from_be_bytes([hdr[0], hdr[1], hdr[2], hdr[3]]) as usize;
            if payload_len > self.max_frame_bytes {
                let max = self.max_frame_bytes;
                self.reset_buffer();
                return Err(anyhow!(
                    "CultNet frame length {payload_len} exceeds maximum allowed {max} bytes"
                ));
            }
            let Some(total_len) = FRAME_HEADER_BYTES.checked_add(payload_len) else {
                self.reset_buffer();
                return Err(anyhow!("CultNet frame length {payload_len} overflows usize"));
            };

            let current_buffered = self.buffered_bytes();
            if current_buffered < total_len {
                let needed = total_len - current_buffered;
                if remaining.len() < needed {
                    self.buffer.extend_from_slice(remaining);
                    break;
                }
                self.buffer.extend_from_slice(&remaining[..needed]);
                remaining = &remaining[needed..];
            }

            let payload_start = self.read_offset + FRAME_HEADER_BYTES;
            let payload_end = self.read_offset + total_len;
            frames.push(self.buffer[payload_start..payload_end].to_vec());
            self.read_offset = payload_end;
            self.compact_if_needed();
        }

        self.compact_if_needed();
        Ok(frames)
    }
}

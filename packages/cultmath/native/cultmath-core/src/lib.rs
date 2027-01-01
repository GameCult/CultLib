#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct CultMathColor32 {
    pub r: u8,
    pub g: u8,
    pub b: u8,
    pub a: u8,
}

#[no_mangle]
pub unsafe extern "C" fn cultmath_apollonian_voronoi_tones(
    xs: *const f32,
    ys: *const f32,
    tones: *const u8,
    spans: *const f32,
    count: usize,
    resolution_y: f32,
    frame_index: i32,
    out_colors: *mut CultMathColor32,
) -> i32 {
    if count == 0 {
        return 0;
    }

    if xs.is_null() || ys.is_null() || tones.is_null() || spans.is_null() || out_colors.is_null() {
        return -1;
    }

    if !is_aligned(xs)
        || !is_aligned(ys)
        || !is_aligned(tones)
        || !is_aligned(spans)
        || !is_aligned(out_colors)
    {
        return -1;
    }

    let Some(f32_bytes) = count.checked_mul(std::mem::size_of::<f32>()) else {
        return -1;
    };
    let Some(u8_bytes) = count.checked_mul(std::mem::size_of::<u8>()) else {
        return -1;
    };
    let Some(out_bytes) = count.checked_mul(std::mem::size_of::<CultMathColor32>()) else {
        return -1;
    };

    let max_isize = isize::MAX as usize;
    if f32_bytes > max_isize || u8_bytes > max_isize || out_bytes > max_isize {
        return -1;
    }

    let out_start = out_colors as usize;
    let Some(out_end) = out_start.checked_add(out_bytes) else {
        return -1;
    };
    if overlaps(xs as usize, f32_bytes, out_start, out_end)
        || overlaps(ys as usize, f32_bytes, out_start, out_end)
        || overlaps(tones as usize, u8_bytes, out_start, out_end)
        || overlaps(spans as usize, f32_bytes, out_start, out_end)
    {
        return -1;
    }

    let xs = unsafe { std::slice::from_raw_parts(xs, count) };
    let ys = unsafe { std::slice::from_raw_parts(ys, count) };
    let tones = unsafe { std::slice::from_raw_parts(tones, count) };
    let spans = unsafe { std::slice::from_raw_parts(spans, count) };
    let out_colors = unsafe { std::slice::from_raw_parts_mut(out_colors, count) };
    for index in 0..count {
        out_colors[index] = tone_color(
            xs[index],
            ys[index],
            resolution_y,
            frame_index,
            tones[index],
            spans[index],
        );
    }

    0
}

fn is_aligned<T>(ptr: *const T) -> bool {
    ptr.align_offset(std::mem::align_of::<T>()) == 0
}

fn overlaps(in_start: usize, in_bytes: usize, out_start: usize, out_end: usize) -> bool {
    match in_start.checked_add(in_bytes) {
        Some(in_end) => in_start < out_end && out_start < in_end,
        None => true,
    }
}

fn tone_color(px: f32, py: f32, resolution_y: f32, frame_index: i32, tone: u8, span: f32) -> CultMathColor32 {
    let sample = stable_sample(px, py, resolution_y, frame_index, tone, span);
    let luminance = saturate(sample.0 * 0.299 + sample.1 * 0.587 + sample.2 * 0.114);
    match tone {
        3 => {
            let glow = 0.62 + luminance * 0.38;
            color(255.0 * glow, 96.0 * glow, 14.0 * glow)
        }
        4 => {
            let glow = 0.68 + luminance * 0.32;
            color(245.0 * glow, 248.0 * glow, 252.0 * glow)
        }
        _ => {
            let (gain, lift) = match tone {
                1 => (0.42, 14.0),
                2 => (1.05, 24.0),
                _ => (0.24, 4.0),
            };
            color(
                lift + sample.0 * 255.0 * gain,
                lift + sample.1 * 255.0 * gain,
                lift + sample.2 * 255.0 * gain,
            )
        }
    }
}

fn stable_sample(px: f32, py: f32, resolution_y: f32, frame_index: i32, tone: u8, span: f32) -> (f32, f32, f32) {
    let seed = px * 12.9898 + py * 78.233 + hash1((tone as f32 + 1.0) * 19.19);
    let jitter_x = (hash1(seed) - 0.5) * span;
    let jitter_y = (hash1(seed + 37.17) - 0.5) * span;
    voronoi(px + jitter_x, py + jitter_y, resolution_y, frame_index)
}

fn max_nan(a: f32, b: f32) -> f32 {
    if a.is_nan() || b.is_nan() {
        f32::NAN
    } else {
        a.max(b)
    }
}

fn voronoi(px: f32, py: f32, resolution_y: f32, frame_index: i32) -> (f32, f32, f32) {
    let time = frame_index as f32 / 120.0;
    let scale = 6.0;
    let resolution_y = max_nan(1.0, resolution_y);
    let x = scale * px / resolution_y;
    let y = scale * py / resolution_y;
    let nx = x.floor();
    let ny = y.floor();
    let fx = frac(x);
    let fy = frac(y);
    let mut distance = 8.0;
    let mut red = 0.0;
    let mut green = 0.0;
    let mut blue = 0.0;
    let smoothness = 0.005;

    for j in -2..=2 {
        for i in -2..=2 {
            let gx = i as f32;
            let gy = j as f32;
            let (mut ox, mut oy) = hash2(nx + gx, ny + gy);
            let weight = ox * 0.5 + 0.5;
            ox = 0.5 + 0.5 * (time + 6.2831 * ox).sin();
            oy = 0.5 + 0.5 * (time + 6.2831 * oy).sin();
            let dx = (gx - fx + ox).abs();
            let dy = (gy - fy + oy).abs();
            let d = max_nan(dx, dy) * weight;
            let seed = hash1((nx + gx) * 7.0 + (ny + gy) * 113.0);
            let hue = frac((nx + gx) * 0.173 + (ny + gy) * 0.379 + seed * 0.431);
            let (candidate_red, candidate_green, candidate_blue) = pastel_spectrum(hue);
            let h = smoothstep(0.0, 1.0, 0.5 + 0.5 * (distance - d) / smoothness);
            let correction = h * (1.0 - h) * smoothness / (1.0 + 3.0 * smoothness);
            distance = lerp(distance, d, h) - correction;
            red = lerp(red, candidate_red, h) - correction;
            green = lerp(green, candidate_green, h) - correction;
            blue = lerp(blue, candidate_blue, h) - correction;
        }
    }

    let edge_dimming = 1.0 - 0.1 * smoothstep(0.04, 0.05, distance);
    (
        saturate(red * edge_dimming),
        saturate(green * edge_dimming),
        saturate(blue * edge_dimming),
    )
}

fn hash1(value: f32) -> f32 {
    frac(value.sin() * 43758.5453)
}

fn hash2(x: f32, y: f32) -> (f32, f32) {
    (
        frac((x * 127.1 + y * 311.7).sin() * 43758.5453),
        frac((x * 269.5 + y * 183.3).sin() * 43758.5453),
    )
}

fn frac(value: f32) -> f32 {
    value - value.floor()
}

fn saturate(value: f32) -> f32 {
    if value.is_nan() {
        0.0
    } else {
        value.clamp(0.0, 1.0)
    }
}

fn smoothstep(edge0: f32, edge1: f32, value: f32) -> f32 {
    let t = saturate((value - edge0) / (edge1 - edge0));
    t * t * (3.0 - 2.0 * t)
}

fn lerp(start: f32, end: f32, amount: f32) -> f32 {
    start + (end - start) * amount
}

fn pastel_spectrum(hue: f32) -> (f32, f32, f32) {
    hsv_to_rgb(hue, 0.52, 0.98)
}

fn hsv_to_rgb(hue: f32, saturation: f32, value: f32) -> (f32, f32, f32) {
    let h = frac(hue) * 6.0;
    let c = value * saturation;
    let x = c * (1.0 - ((h % 2.0) - 1.0).abs());
    let m = value - c;
    let (r, g, b) = if h < 1.0 {
        (c, x, 0.0)
    } else if h < 2.0 {
        (x, c, 0.0)
    } else if h < 3.0 {
        (0.0, c, x)
    } else if h < 4.0 {
        (0.0, x, c)
    } else if h < 5.0 {
        (x, 0.0, c)
    } else {
        (c, 0.0, x)
    };

    (r + m, g + m, b + m)
}

fn color(r: f32, g: f32, b: f32) -> CultMathColor32 {
    CultMathColor32 {
        r: clamp_byte(r),
        g: clamp_byte(g),
        b: clamp_byte(b),
        a: 255,
    }
}

fn clamp_byte(value: f32) -> u8 {
    if value.is_nan() {
        0
    } else {
        value.clamp(0.0, 255.0) as u8
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn batch_sampler_writes_colors() {
        let xs = [0.0, 20.0, 100.0];
        let ys = [0.0, 30.0, 140.0];
        let tones = [0, 3, 4];
        let spans = [1920.0, 8.0, 8.0];
        let mut out = [CultMathColor32::default(); 3];
        let rc = unsafe {
            cultmath_apollonian_voronoi_tones(
                xs.as_ptr(),
                ys.as_ptr(),
                tones.as_ptr(),
                spans.as_ptr(),
                xs.len(),
                1080.0,
                12,
                out.as_mut_ptr(),
            )
        };
        assert_eq!(rc, 0);
        assert!(out.iter().any(|color| color.r != 0 || color.g != 0 || color.b != 0));
    }

    #[test]
    fn zero_count_returns_zero_even_with_null_pointers() {
        let rc = unsafe {
            cultmath_apollonian_voronoi_tones(
                std::ptr::null(),
                std::ptr::null(),
                std::ptr::null(),
                std::ptr::null(),
                0,
                1080.0,
                0,
                std::ptr::null_mut(),
            )
        };
        assert_eq!(rc, 0);
    }

    #[test]
    fn rejects_null_misaligned_overflowing_and_overlapping_buffers() {
        let xs = [0.0f32; 4];
        let ys = [0.0f32; 4];
        let tones = [0u8; 4];
        let spans = [8.0f32; 4];
        let mut out = [CultMathColor32::default(); 4];

        // Null pointer with non-zero count
        assert_eq!(
            unsafe {
                cultmath_apollonian_voronoi_tones(
                    std::ptr::null(),
                    ys.as_ptr(),
                    tones.as_ptr(),
                    spans.as_ptr(),
                    1,
                    1080.0,
                    0,
                    out.as_mut_ptr(),
                )
            },
            -1
        );

        // Misaligned f32 pointer
        let unaligned_bytes = [0u8; 16];
        let unaligned_f32 = unsafe { unaligned_bytes.as_ptr().add(1) as *const f32 };
        assert_eq!(
            unsafe {
                cultmath_apollonian_voronoi_tones(
                    unaligned_f32,
                    ys.as_ptr(),
                    tones.as_ptr(),
                    spans.as_ptr(),
                    1,
                    1080.0,
                    0,
                    out.as_mut_ptr(),
                )
            },
            -1
        );

        // Overflowing count (> isize::MAX bytes)
        assert_eq!(
            unsafe {
                cultmath_apollonian_voronoi_tones(
                    xs.as_ptr(),
                    ys.as_ptr(),
                    tones.as_ptr(),
                    spans.as_ptr(),
                    (isize::MAX as usize) / std::mem::size_of::<f32>() + 1,
                    1080.0,
                    0,
                    out.as_mut_ptr(),
                )
            },
            -1
        );

        // Overlapping input and output buffers
        let mut shared = [CultMathColor32::default(); 4];
        let shared_f32 = shared.as_ptr() as *const f32;
        assert_eq!(
            unsafe {
                cultmath_apollonian_voronoi_tones(
                    shared_f32,
                    ys.as_ptr(),
                    tones.as_ptr(),
                    spans.as_ptr(),
                    2,
                    1080.0,
                    0,
                    shared.as_mut_ptr(),
                )
            },
            -1
        );
    }

    #[test]
    fn nan_inputs_clamp_cleanly_to_bytes() {
        let xs = [f32::NAN, f32::INFINITY];
        let ys = [f32::NAN, -f32::INFINITY];
        let tones = [0u8, 3u8];
        let spans = [f32::NAN, 8.0];
        let mut out = [CultMathColor32::default(); 2];
        let rc = unsafe {
            cultmath_apollonian_voronoi_tones(
                xs.as_ptr(),
                ys.as_ptr(),
                tones.as_ptr(),
                spans.as_ptr(),
                xs.len(),
                1080.0,
                1,
                out.as_mut_ptr(),
            )
        };
        assert_eq!(rc, 0);
        assert_eq!(out[0].a, 255);
        assert_eq!(out[1].a, 255);
    }

    #[test]
    fn nan_resolution_y_and_partial_nan_coordinates_match_managed_output() {
        let xs = [f32::NAN, f32::INFINITY, 10.0, 10.0];
        let ys = [f32::NAN, -f32::INFINITY, 20.0, f32::NAN];
        let tones = [0u8, 3u8, 4u8, 0u8];
        let spans = [f32::NAN, 8.0, 8.0, 8.0];
        let mut out = [CultMathColor32::default(); 4];
        let rc = unsafe {
            cultmath_apollonian_voronoi_tones(
                xs.as_ptr(),
                ys.as_ptr(),
                tones.as_ptr(),
                spans.as_ptr(),
                xs.len(),
                f32::NAN,
                1,
                out.as_mut_ptr(),
            )
        };
        assert_eq!(rc, 0);
        assert_eq!(out[0], CultMathColor32 { r: 4, g: 4, b: 4, a: 255 });
        assert_eq!(out[1], CultMathColor32 { r: 158, g: 59, b: 8, a: 255 });
        assert_eq!(out[2], CultMathColor32 { r: 166, g: 168, b: 171, a: 255 });

        let mut partial_out = [CultMathColor32::default(); 2];
        let pxs = [f32::NAN, 10.0];
        let pys = [10.0, f32::NAN];
        let ptones = [0u8, 0u8];
        let pspans = [8.0, 8.0];
        let rc2 = unsafe {
            cultmath_apollonian_voronoi_tones(
                pxs.as_ptr(),
                pys.as_ptr(),
                ptones.as_ptr(),
                pspans.as_ptr(),
                pxs.len(),
                1080.0,
                1,
                partial_out.as_mut_ptr(),
            )
        };
        assert_eq!(rc2, 0);
        assert_eq!(partial_out[0], CultMathColor32 { r: 4, g: 4, b: 4, a: 255 });
        assert_eq!(partial_out[1], CultMathColor32 { r: 4, g: 4, b: 4, a: 255 });
    }
}

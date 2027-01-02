#ifndef CULTMATH_CORE_H
#define CULTMATH_CORE_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct CultMathColor32 {
    uint8_t r;
    uint8_t g;
    uint8_t b;
    uint8_t a;
} CultMathColor32;

/*
 * Evaluates tone-mapped Voronoi colors for `count` samples.
 * Returns 0 on success (including `count == 0`), or -1 if `count > 0` and any
 * buffer pointer is null, misaligned, overflows `ptrdiff_t`, or overlaps `out_colors`.
 */
int32_t cultmath_apollonian_voronoi_tones(
    const float *xs,
    const float *ys,
    const uint8_t *tones,
    const float *spans,
    size_t count,
    float resolution_y,
    int32_t frame_index,
    CultMathColor32 *out_colors);

#ifdef __cplusplus
}
#endif

#endif /* CULTMATH_CORE_H */

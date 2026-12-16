#ifndef SCREENBRIDGE_GEOMETRY_H
#define SCREENBRIDGE_GEOMETRY_H

#include <stdbool.h>

typedef struct SbRect {
    int x;
    int y;
    int w;
    int h;
} SbRect;

typedef struct SbVertex {
    float x;
    float y;
    float u;
    float v;
} SbVertex;

/*
 * Computes the logical display dimensions from physical 0-degree panel size and
 * logical clockwise rotation angle (0, 90, 180, 270 matching XRandR:
 * 90 = right, 270 = left).
 */
bool sb_logical_dimensions(int phys_w, int phys_h, int rotation_deg, int *logical_w, int *logical_h);

/*
 * Aspect-ratio-fits a source video size (src_w x src_h) inside a logical
 * destination rectangle, returning the letterboxed/pillarboxed logical rect.
 */
SbRect sb_fit_aspect_rect(int src_w, int src_h, SbRect dst);

/*
 * Transforms a logical rectangle (top-left origin in logical display space)
 * into both:
 *   - phys_top_left: physical 0-degree top-left pixel rect
 *   - gl_viewport:   physical 0-degree OpenGL bottom-left glViewport rect
 */
bool sb_logical_to_physical_rect(
    SbRect logical_rect,
    int phys_w,
    int phys_h,
    int rotation_deg,
    SbRect *phys_top_left,
    SbRect *gl_viewport);

/*
 * Populates 6 vertices (2 triangles covering NDC [-1, 1] x [-1, 1]) with UV
 * coordinates rotated by rotation_deg so video frames decoded in upright
 * logical orientation scan out upright on a physically 0-degree panel without
 * Xorg RandR shadow-framebuffer rotation copies.
 */
bool sb_build_rotated_quad(int rotation_deg, SbVertex out_vertices[6]);

#endif /* SCREENBRIDGE_GEOMETRY_H */

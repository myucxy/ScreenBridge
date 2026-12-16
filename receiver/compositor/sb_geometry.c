#include "sb_geometry.h"

#include <stdint.h>

static bool valid_rotation(int rotation_deg) {
    return rotation_deg == 0 || rotation_deg == 90 || rotation_deg == 180 || rotation_deg == 270;
}

bool sb_logical_dimensions(int phys_w, int phys_h, int rotation_deg, int *logical_w, int *logical_h) {
    if (phys_w <= 0 || phys_h <= 0 || !valid_rotation(rotation_deg) || !logical_w || !logical_h) {
        return false;
    }
    if (rotation_deg == 90 || rotation_deg == 270) {
        *logical_w = phys_h;
        *logical_h = phys_w;
    } else {
        *logical_w = phys_w;
        *logical_h = phys_h;
    }
    return true;
}

SbRect sb_fit_aspect_rect(int src_w, int src_h, SbRect dst) {
    if (src_w <= 0 || src_h <= 0 || dst.w <= 0 || dst.h <= 0) {
        return dst;
    }
    int64_t lhs = (int64_t)src_w * (int64_t)dst.h;
    int64_t rhs = (int64_t)dst.w * (int64_t)src_h;
    if (lhs == rhs) {
        return dst;
    }
    SbRect out = dst;
    if (lhs > rhs) {
        /* Source is wider than destination: fit width, center vertically. */
        int scaled_h = (int)(((int64_t)dst.w * (int64_t)src_h + src_w / 2) / src_w);
        if (scaled_h < 1) scaled_h = 1;
        if (scaled_h > dst.h) scaled_h = dst.h;
        out.h = scaled_h;
        out.y = dst.y + (dst.h - scaled_h) / 2;
    } else {
        /* Source is taller than destination: fit height, center horizontally. */
        int scaled_w = (int)(((int64_t)dst.h * (int64_t)src_w + src_h / 2) / src_h);
        if (scaled_w < 1) scaled_w = 1;
        if (scaled_w > dst.w) scaled_w = dst.w;
        out.w = scaled_w;
        out.x = dst.x + (dst.w - scaled_w) / 2;
    }
    return out;
}

bool sb_logical_to_physical_rect(
    SbRect logical_rect,
    int phys_w,
    int phys_h,
    int rotation_deg,
    SbRect *phys_top_left,
    SbRect *gl_viewport) {
    int log_w = 0, log_h = 0;
    if (!sb_logical_dimensions(phys_w, phys_h, rotation_deg, &log_w, &log_h)) {
        return false;
    }
    if (logical_rect.w <= 0 || logical_rect.h <= 0 ||
        logical_rect.x < 0 || logical_rect.y < 0 ||
        logical_rect.x + logical_rect.w > log_w ||
        logical_rect.y + logical_rect.h > log_h) {
        return false;
    }

    SbRect p = {0, 0, 0, 0};
    switch (rotation_deg) {
    case 0:
        p.x = logical_rect.x;
        p.y = logical_rect.y;
        p.w = logical_rect.w;
        p.h = logical_rect.h;
        break;
    case 90:
        /* XRandR right: px = phys_w - ly, py = lx */
        p.x = phys_w - (logical_rect.y + logical_rect.h);
        p.y = logical_rect.x;
        p.w = logical_rect.h;
        p.h = logical_rect.w;
        break;
    case 180:
        p.x = phys_w - (logical_rect.x + logical_rect.w);
        p.y = phys_h - (logical_rect.y + logical_rect.h);
        p.w = logical_rect.w;
        p.h = logical_rect.h;
        break;
    case 270:
        /* XRandR left: px = ly, py = phys_h - lx */
        p.x = logical_rect.y;
        p.y = phys_h - (logical_rect.x + logical_rect.w);
        p.w = logical_rect.h;
        p.h = logical_rect.w;
        break;
    default:
        return false;
    }

    if (phys_top_left) {
        *phys_top_left = p;
    }
    if (gl_viewport) {
        gl_viewport->x = p.x;
        gl_viewport->y = phys_h - (p.y + p.h);
        gl_viewport->w = p.w;
        gl_viewport->h = p.h;
    }
    return true;
}

bool sb_build_rotated_quad(int rotation_deg, SbVertex out_vertices[6]) {
    if (!valid_rotation(rotation_deg) || !out_vertices) {
        return false;
    }

    /*
     * Physical viewport NDC corners:
     *   TL = (-1,  1), TR = ( 1,  1)
     *   BL = (-1, -1), BR = ( 1, -1)
     *
     * Video texture coordinates (top-left origin):
     *   video TL = (0, 0), TR = (1, 0)
     *   video BL = (0, 1), BR = (1, 1)
     */
    float tl_u, tl_v, tr_u, tr_v, bl_u, bl_v, br_u, br_v;
    switch (rotation_deg) {
    case 0:
        tl_u = 0.0f; tl_v = 0.0f;
        tr_u = 1.0f; tr_v = 0.0f;
        bl_u = 0.0f; bl_v = 1.0f;
        br_u = 1.0f; br_v = 1.0f;
        break;
    case 90:
        /* XRandR right: phys TL=video BL, phys TR=video TL, phys BL=video BR, phys BR=video TR */
        tl_u = 0.0f; tl_v = 1.0f;
        tr_u = 0.0f; tr_v = 0.0f;
        bl_u = 1.0f; bl_v = 1.0f;
        br_u = 1.0f; br_v = 0.0f;
        break;
    case 180:
        tl_u = 1.0f; tl_v = 1.0f;
        tr_u = 0.0f; tr_v = 1.0f;
        bl_u = 1.0f; bl_v = 0.0f;
        br_u = 0.0f; br_v = 0.0f;
        break;
    case 270:
        /* XRandR left: phys TL=video TR, phys TR=video BR, phys BL=video TL, phys BR=video BL */
        tl_u = 1.0f; tl_v = 0.0f;
        tr_u = 1.0f; tr_v = 1.0f;
        bl_u = 0.0f; bl_v = 0.0f;
        br_u = 0.0f; br_v = 1.0f;
        break;
    default:
        return false;
    }

    /* Two CCW triangles covering [-1, 1] x [-1, 1]: (TR, TL, BL) and (BL, BR, TR) */
    out_vertices[0] = (SbVertex){  1.0f,  1.0f, tr_u, tr_v };
    out_vertices[1] = (SbVertex){ -1.0f,  1.0f, tl_u, tl_v };
    out_vertices[2] = (SbVertex){ -1.0f, -1.0f, bl_u, bl_v };
    out_vertices[3] = (SbVertex){ -1.0f, -1.0f, bl_u, bl_v };
    out_vertices[4] = (SbVertex){  1.0f, -1.0f, br_u, br_v };
    out_vertices[5] = (SbVertex){  1.0f,  1.0f, tr_u, tr_v };
    return true;
}

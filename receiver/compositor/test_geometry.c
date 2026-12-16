#include "sb_geometry.h"

#include <assert.h>
#include <math.h>
#include <stdio.h>

static void assert_rect_eq(SbRect a, SbRect b) {
    assert(a.x == b.x && a.y == b.y && a.w == b.w && a.h == b.h);
}

static void assert_near(float a, float b) {
    assert(fabsf(a - b) < 1e-5f);
}

int main(void) {
    int lw = 0, lh = 0;

    /* 2K panel (2560x1440) rotated 270 deg (XRandR left -> 1440x2560 portrait). */
    assert(sb_logical_dimensions(2560, 1440, 270, &lw, &lh));
    assert(lw == 1440 && lh == 2560);

    /* Top half split (1440x1280 at y=0) -> physical left half (0,0,1280,1440). */
    SbRect phys, glvp;
    assert(sb_logical_to_physical_rect((SbRect){0, 0, 1440, 1280}, 2560, 1440, 270, &phys, &glvp));
    assert_rect_eq(phys, (SbRect){0, 0, 1280, 1440});
    assert_rect_eq(glvp, (SbRect){0, 0, 1280, 1440});

    /* Bottom half split (1440x1280 at y=1280) -> physical right half (1280,0,1280,1440). */
    assert(sb_logical_to_physical_rect((SbRect){0, 1280, 1440, 1280}, 2560, 1440, 270, &phys, &glvp));
    assert_rect_eq(phys, (SbRect){1280, 0, 1280, 1440});
    assert_rect_eq(glvp, (SbRect){1280, 0, 1280, 1440});

    /* 90 deg (XRandR right -> 1440x2560 portrait): top half maps to physical right half. */
    assert(sb_logical_to_physical_rect((SbRect){0, 0, 1440, 1280}, 2560, 1440, 90, &phys, &glvp));
    assert_rect_eq(phys, (SbRect){1280, 0, 1280, 1440});
    assert_rect_eq(glvp, (SbRect){1280, 0, 1280, 1440});

    /* Asymmetric sub-rect check for 270 deg: right half of logical portrait (x=720..1440, y=0..1280)
     * must map to physical top half (py=0..720, gl_y=720..1440). */
    assert(sb_logical_to_physical_rect((SbRect){720, 0, 720, 1280}, 2560, 1440, 270, &phys, &glvp));
    assert_rect_eq(phys, (SbRect){0, 0, 1280, 720});
    assert_rect_eq(glvp, (SbRect){0, 720, 1280, 720});

    /* 180 deg inverted check. */
    assert(sb_logical_to_physical_rect((SbRect){0, 0, 1280, 1440}, 2560, 1440, 180, &phys, &glvp));
    assert_rect_eq(phys, (SbRect){1280, 0, 1280, 1440});
    assert_rect_eq(glvp, (SbRect){1280, 0, 1280, 1440});

    /* 0 deg split left/right check. */
    assert(sb_logical_to_physical_rect((SbRect){0, 0, 1280, 1440}, 2560, 1440, 0, &phys, &glvp));
    assert_rect_eq(phys, (SbRect){0, 0, 1280, 1440});
    assert_rect_eq(glvp, (SbRect){0, 0, 1280, 1440});

    /* Out-of-bounds rejection. */
    assert(!sb_logical_to_physical_rect((SbRect){0, 1281, 1440, 1280}, 2560, 1440, 270, &phys, &glvp));
    assert(!sb_logical_to_physical_rect((SbRect){0, 0, 1440, 1280}, 2560, 1440, 45, &phys, &glvp));

    /* Aspect fit check: 16:9 inside 1440x1280 portrait half -> 1440x810 centered at y=235. */
    SbRect fitted = sb_fit_aspect_rect(1920, 1080, (SbRect){0, 0, 1440, 1280});
    assert_rect_eq(fitted, (SbRect){0, 235, 1440, 810});

    /* Quad UV rotation check for 270 deg. */
    SbVertex v[6];
    assert(sb_build_rotated_quad(270, v));
    /* v[0] is phys TR -> video BR (1, 1) */
    assert_near(v[0].u, 1.0f);
    assert_near(v[0].v, 1.0f);
    /* v[1] is phys TL -> video TR (1, 0) */
    assert_near(v[1].u, 1.0f);
    assert_near(v[1].v, 0.0f);
    /* v[2] is phys BL -> video TL (0, 0) */
    assert_near(v[2].u, 0.0f);
    assert_near(v[2].v, 0.0f);
    /* v[4] is phys BR -> video BL (0, 1) */
    assert_near(v[4].u, 0.0f);
    assert_near(v[4].v, 1.0f);

    /* Quad UV rotation check for 90 deg. */
    assert(sb_build_rotated_quad(90, v));
    /* v[0] is phys TR -> video TL (0, 0) */
    assert_near(v[0].u, 0.0f);
    assert_near(v[0].v, 0.0f);
    /* v[1] is phys TL -> video BL (0, 1) */
    assert_near(v[1].u, 0.0f);
    assert_near(v[1].v, 1.0f);

    printf("sb_geometry unit tests passed\n");
    return 0;
}

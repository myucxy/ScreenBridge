#define _GNU_SOURCE

#include "sb_dmabuf_proto.h"
#include "sb_geometry.h"

#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/epoll.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <unistd.h>

#include <drm_fourcc.h>
#include <EGL/egl.h>
#include <EGL/eglext.h>
#include <GLES2/gl2.h>
#include <GLES2/gl2ext.h>

#include <X11/Xatom.h>
#include <X11/Xlib.h>
#include <X11/Xutil.h>

#ifndef DRM_FORMAT_MOD_INVALID
#define DRM_FORMAT_MOD_INVALID ((1ULL << 56) - 1)
#endif

#ifndef EGL_LINUX_DMA_BUF_EXT
#define EGL_LINUX_DMA_BUF_EXT 0x3270
#endif

#ifndef EGL_DMA_BUF_PLANE0_MODIFIER_LO_EXT
#define EGL_DMA_BUF_PLANE0_MODIFIER_LO_EXT 0x3443
#define EGL_DMA_BUF_PLANE0_MODIFIER_HI_EXT 0x3444
#define EGL_DMA_BUF_PLANE1_MODIFIER_LO_EXT 0x3445
#define EGL_DMA_BUF_PLANE1_MODIFIER_HI_EXT 0x3446
#define EGL_DMA_BUF_PLANE2_MODIFIER_LO_EXT 0x3447
#define EGL_DMA_BUF_PLANE2_MODIFIER_HI_EXT 0x3448
#define EGL_DMA_BUF_PLANE3_FD_EXT          0x3440
#define EGL_DMA_BUF_PLANE3_OFFSET_EXT      0x3441
#define EGL_DMA_BUF_PLANE3_PITCH_EXT       0x3442
#define EGL_DMA_BUF_PLANE3_MODIFIER_LO_EXT 0x3449
#define EGL_DMA_BUF_PLANE3_MODIFIER_HI_EXT 0x344A
#endif

#ifndef EGL_ITU_REC601_EXT
#define EGL_ITU_REC601_EXT  0x327F
#define EGL_ITU_REC709_EXT  0x3280
#define EGL_ITU_REC2020_EXT 0x3281
#endif

#ifndef EGL_YUV_FULL_RANGE_EXT
#define EGL_YUV_FULL_RANGE_EXT   0x3282
#define EGL_YUV_NARROW_RANGE_EXT 0x3283
#endif

#ifndef EGL_YUV_COLOR_SPACE_HINT_EXT
#define EGL_YUV_COLOR_SPACE_HINT_EXT 0x327B
#define EGL_SAMPLE_RANGE_HINT_EXT    0x327C
#endif

#define MAX_CLIENTS 8

static volatile sig_atomic_t g_stop = 0;

static void handle_signal(int sig) {
    (void)sig;
    g_stop = 1;
}

typedef struct SlotImage {
    bool     valid;
    bool     separate_layers;
    uint64_t frame_seq;
    int      client_fd;
    uint32_t width;
    uint32_t height;
    uint8_t  color_space;
    uint8_t  color_range;
    int      num_images;
    EGLImageKHR images[2];
} SlotImage;

typedef struct SlotState {
    bool      rect_configured;
    SbRect    logical_rect;
    int       client_fd;
    bool      first_frame_acked;
    SlotImage current;
    SlotImage pending;
    GLuint    textures[2];
} SlotState;

typedef struct ClientConn {
    int fd;
    int slot; /* -1 until HELLO */
} ClientConn;

typedef struct Compositor {
    /* Config */
    char   sock_path[256];
    SbRect output_rect;
    int    rotation_deg;
    bool   no_vsync;

    /* X11 */
    Display *xdisplay;
    Window   xwindow;
    Colormap xcolormap;
    Cursor   blank_cursor;

    /* EGL / GLES2 */
    EGLDisplay egl_dpy;
    EGLContext egl_ctx;
    EGLSurface egl_surf;
    bool       has_dmabuf_import;
    bool       has_dmabuf_modifiers;

    PFNEGLCREATEIMAGEKHRPROC            eglCreateImageKHR;
    PFNEGLDESTROYIMAGEKHRPROC           eglDestroyImageKHR;
    PFNGLEGLIMAGETARGETTEXTURE2DOESPROC glEGLImageTargetTexture2DOES;

    GLuint prog_composed;
    GLuint prog_nv12;
    GLint  u_composed_tex;
    GLint  u_nv12_tex_y;
    GLint  u_nv12_tex_uv;
    GLint  u_nv12_yuv_mat;
    GLint  u_nv12_yuv_off;
    GLuint vbo;

    /* IPC */
    int        listen_fd;
    int        epoll_fd;
    ClientConn clients[MAX_CLIENTS];
    SlotState  slots[SB_MAX_SLOTS];

    /* Control line buffer */
    char   stdin_buf[1024];
    size_t stdin_len;

    bool dirty;
} Compositor;

static bool has_extension(const char *exts, const char *needle) {
    if (!exts || !needle) return false;
    size_t nlen = strlen(needle);
    const char *p = exts;
    while ((p = strstr(p, needle)) != NULL) {
        bool left_ok = (p == exts) || (p[-1] == ' ');
        bool right_ok = (p[nlen] == '\0') || (p[nlen] == ' ');
        if (left_ok && right_ok) return true;
        p += nlen;
    }
    return false;
}

static void close_fds(int *fds, int count) {
    for (int i = 0; i < count; ++i) {
        if (fds[i] >= 0) {
            close(fds[i]);
            fds[i] = -1;
        }
    }
}

static bool send_ack(int fd, uint32_t status, uint64_t retired_seq) {
    if (fd < 0) return false;
    SbDmabufAckMsg ack;
    memset(&ack, 0, sizeof(ack));
    ack.magic = SB_DMABUF_MAGIC;
    ack.version = SB_DMABUF_VERSION;
    ack.type = SB_MSG_ACK;
    ack.status = status;
    ack.retired_seq = retired_seq;
    ssize_t n = send(fd, &ack, sizeof(ack), MSG_NOSIGNAL | MSG_DONTWAIT);
    return n == (ssize_t)sizeof(ack);
}

static void destroy_slot_image(Compositor *c, SlotImage *img) {
    if (!img->valid) return;
    for (int i = 0; i < img->num_images; ++i) {
        if (img->images[i] != EGL_NO_IMAGE_KHR && c->eglDestroyImageKHR) {
            c->eglDestroyImageKHR(c->egl_dpy, img->images[i]);
        }
        img->images[i] = EGL_NO_IMAGE_KHR;
    }
    memset(img, 0, sizeof(*img));
    img->client_fd = -1;
}

static GLuint compile_shader(GLenum type, const char *src) {
    GLuint s = glCreateShader(type);
    if (!s) return 0;
    glShaderSource(s, 1, &src, NULL);
    glCompileShader(s);
    GLint ok = 0;
    glGetShaderiv(s, GL_COMPILE_STATUS, &ok);
    if (!ok) {
        char log[512];
        glGetShaderInfoLog(s, sizeof(log), NULL, log);
        fprintf(stderr, "screenbridge-compositor: shader compile error: %s\n", log);
        glDeleteShader(s);
        return 0;
    }
    return s;
}

static GLuint link_program(const char *vs_src, const char *fs_src) {
    GLuint vs = compile_shader(GL_VERTEX_SHADER, vs_src);
    if (!vs) return 0;
    GLuint fs = compile_shader(GL_FRAGMENT_SHADER, fs_src);
    if (!fs) {
        glDeleteShader(vs);
        return 0;
    }
    GLuint prog = glCreateProgram();
    glAttachShader(prog, vs);
    glAttachShader(prog, fs);
    glBindAttribLocation(prog, 0, "aPos");
    glBindAttribLocation(prog, 1, "aTex");
    glLinkProgram(prog);
    glDeleteShader(vs);
    glDeleteShader(fs);
    GLint ok = 0;
    glGetProgramiv(prog, GL_LINK_STATUS, &ok);
    if (!ok) {
        char log[512];
        glGetProgramInfoLog(prog, sizeof(log), NULL, log);
        fprintf(stderr, "screenbridge-compositor: program link error: %s\n", log);
        glDeleteProgram(prog);
        return 0;
    }
    return prog;
}

static void update_quad_vbo(Compositor *c) {
    SbVertex verts[6];
    if (!sb_build_rotated_quad(c->rotation_deg, verts)) {
        sb_build_rotated_quad(0, verts);
    }
    glBindBuffer(GL_ARRAY_BUFFER, c->vbo);
    glBufferData(GL_ARRAY_BUFFER, sizeof(verts), verts, GL_STATIC_DRAW);
    glBindBuffer(GL_ARRAY_BUFFER, 0);
}

static bool init_gl_resources(Compositor *c) {
    static const char *kVertexShader =
        "attribute vec2 aPos;\n"
        "attribute vec2 aTex;\n"
        "varying vec2 vTex;\n"
        "void main() {\n"
        "    vTex = aTex;\n"
        "    gl_Position = vec4(aPos, 0.0, 1.0);\n"
        "}\n";

    static const char *kComposedFragShader =
        "#extension GL_OES_EGL_image_external : require\n"
        "precision mediump float;\n"
        "varying vec2 vTex;\n"
        "uniform samplerExternalOES uTex;\n"
        "void main() {\n"
        "    gl_FragColor = vec4(texture2D(uTex, vTex).rgb, 1.0);\n"
        "}\n";

    static const char *kNv12FragShader =
        "#extension GL_OES_EGL_image_external : require\n"
        "precision mediump float;\n"
        "varying vec2 vTex;\n"
        "uniform samplerExternalOES uTexY;\n"
        "uniform samplerExternalOES uTexUV;\n"
        "uniform mat3 uYuvMat;\n"
        "uniform vec3 uYuvOff;\n"
        "void main() {\n"
        "    float y = texture2D(uTexY, vTex).r;\n"
        "    vec2 uv = texture2D(uTexUV, vTex).rg;\n"
        "    vec3 rgb = uYuvMat * (vec3(y, uv.x, uv.y) - uYuvOff);\n"
        "    gl_FragColor = vec4(clamp(rgb, 0.0, 1.0), 1.0);\n"
        "}\n";

    c->prog_composed = link_program(kVertexShader, kComposedFragShader);
    c->prog_nv12 = link_program(kVertexShader, kNv12FragShader);
    if (!c->prog_composed || !c->prog_nv12) {
        return false;
    }

    c->u_composed_tex = glGetUniformLocation(c->prog_composed, "uTex");
    c->u_nv12_tex_y = glGetUniformLocation(c->prog_nv12, "uTexY");
    c->u_nv12_tex_uv = glGetUniformLocation(c->prog_nv12, "uTexUV");
    c->u_nv12_yuv_mat = glGetUniformLocation(c->prog_nv12, "uYuvMat");
    c->u_nv12_yuv_off = glGetUniformLocation(c->prog_nv12, "uYuvOff");

    glGenBuffers(1, &c->vbo);
    update_quad_vbo(c);

    for (uint32_t s = 0; s < SB_MAX_SLOTS; ++s) {
        glGenTextures(2, c->slots[s].textures);
        for (int t = 0; t < 2; ++t) {
            glBindTexture(GL_TEXTURE_EXTERNAL_OES, c->slots[s].textures[t]);
            glTexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
            glTexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
            glTexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
            glTexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        }
        c->slots[s].client_fd = -1;
        c->slots[s].current.client_fd = -1;
        c->slots[s].pending.client_fd = -1;
    }

    glDisable(GL_DEPTH_TEST);
    glDisable(GL_BLEND);
    glClearColor(0.0f, 0.0f, 0.0f, 1.0f);
    return glGetError() == GL_NO_ERROR;
}

static bool init_x11_egl(Compositor *c) {
    c->xdisplay = XOpenDisplay(NULL);
    if (!c->xdisplay) {
        fprintf(stderr, "screenbridge-compositor: failed to open X11 display\n");
        return false;
    }

    int screen = DefaultScreen(c->xdisplay);
    Window root = RootWindow(c->xdisplay, screen);

    c->egl_dpy = eglGetDisplay((EGLNativeDisplayType)c->xdisplay);
    if (c->egl_dpy == EGL_NO_DISPLAY) {
        fprintf(stderr, "screenbridge-compositor: eglGetDisplay failed\n");
        return false;
    }

    EGLint major = 0, minor = 0;
    if (!eglInitialize(c->egl_dpy, &major, &minor)) {
        fprintf(stderr, "screenbridge-compositor: eglInitialize failed\n");
        return false;
    }
    if (!eglBindAPI(EGL_OPENGL_ES_API)) {
        fprintf(stderr, "screenbridge-compositor: eglBindAPI(GLES) failed\n");
        return false;
    }

    const char *egl_exts = eglQueryString(c->egl_dpy, EGL_EXTENSIONS);
    c->has_dmabuf_import = has_extension(egl_exts, "EGL_EXT_image_dma_buf_import");
    c->has_dmabuf_modifiers = has_extension(egl_exts, "EGL_EXT_image_dma_buf_import_modifiers");
    if (!c->has_dmabuf_import) {
        fprintf(stderr, "screenbridge-compositor: EGL_EXT_image_dma_buf_import unavailable\n");
        return false;
    }

    c->eglCreateImageKHR = (PFNEGLCREATEIMAGEKHRPROC)eglGetProcAddress("eglCreateImageKHR");
    c->eglDestroyImageKHR = (PFNEGLDESTROYIMAGEKHRPROC)eglGetProcAddress("eglDestroyImageKHR");
    c->glEGLImageTargetTexture2DOES = (PFNGLEGLIMAGETARGETTEXTURE2DOESPROC)eglGetProcAddress("glEGLImageTargetTexture2DOES");
    if (!c->eglCreateImageKHR || !c->eglDestroyImageKHR || !c->glEGLImageTargetTexture2DOES) {
        fprintf(stderr, "screenbridge-compositor: missing EGLImage/OES_EGL_image_external entrypoints\n");
        return false;
    }

    const EGLint cfg_attrs[] = {
        EGL_SURFACE_TYPE,    EGL_WINDOW_BIT,
        EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT,
        EGL_RED_SIZE,        8,
        EGL_GREEN_SIZE,      8,
        EGL_BLUE_SIZE,       8,
        EGL_ALPHA_SIZE,      0,
        EGL_DEPTH_SIZE,      0,
        EGL_STENCIL_SIZE,    0,
        EGL_NONE
    };
    EGLConfig cfgs[32];
    EGLint num_cfg = 0;
    if (!eglChooseConfig(c->egl_dpy, cfg_attrs, cfgs, 32, &num_cfg) || num_cfg < 1) {
        fprintf(stderr, "screenbridge-compositor: eglChooseConfig failed\n");
        return false;
    }
    EGLConfig cfg = cfgs[0];
    for (EGLint i = 0; i < num_cfg; ++i) {
        EGLint alpha_sz = -1;
        if (eglGetConfigAttrib(c->egl_dpy, cfgs[i], EGL_ALPHA_SIZE, &alpha_sz) && alpha_sz == 0) {
            cfg = cfgs[i];
            break;
        }
    }

    EGLint visual_id = 0;
    if (!eglGetConfigAttrib(c->egl_dpy, cfg, EGL_NATIVE_VISUAL_ID, &visual_id)) {
        fprintf(stderr, "screenbridge-compositor: eglGetConfigAttrib(VISUAL_ID) failed\n");
        return false;
    }

    XVisualInfo vtmpl;
    memset(&vtmpl, 0, sizeof(vtmpl));
    vtmpl.visualid = (VisualID)visual_id;
    int nvis = 0;
    XVisualInfo *vinfo = XGetVisualInfo(c->xdisplay, VisualIDMask, &vtmpl, &nvis);
    if (!vinfo || nvis < 1) {
        fprintf(stderr, "screenbridge-compositor: XGetVisualInfo failed\n");
        if (vinfo) XFree(vinfo);
        return false;
    }

    c->xcolormap = XCreateColormap(c->xdisplay, root, vinfo->visual, AllocNone);
    XSetWindowAttributes swa;
    memset(&swa, 0, sizeof(swa));
    swa.colormap = c->xcolormap;
    swa.background_pixel = BlackPixel(c->xdisplay, screen);
    swa.border_pixel = 0;
    swa.override_redirect = True;
    swa.event_mask = StructureNotifyMask | ExposureMask;

    c->xwindow = XCreateWindow(
        c->xdisplay, root,
        c->output_rect.x, c->output_rect.y,
        (unsigned int)c->output_rect.w, (unsigned int)c->output_rect.h,
        0, vinfo->depth, InputOutput, vinfo->visual,
        CWColormap | CWBackPixel | CWBorderPixel | CWOverrideRedirect | CWEventMask, &swa);
    XFree(vinfo);
    if (!c->xwindow) {
        fprintf(stderr, "screenbridge-compositor: XCreateWindow failed\n");
        return false;
    }

    XStoreName(c->xdisplay, c->xwindow, "ScreenBridge Compositor");

    /* Borderless Motif hints + EWMH fullscreen covering the exact physical 0-deg output
     * so non-compositing Openbox + Xorg DRI3 enables zero-copy hardware page flipping. */
    struct {
        unsigned long flags;
        unsigned long functions;
        unsigned long decorations;
        long          input_mode;
        unsigned long status;
    } motif_hints = { 2, 0, 0, 0, 0 };
    Atom motif_atom = XInternAtom(c->xdisplay, "_MOTIF_WM_HINTS", False);
    XChangeProperty(c->xdisplay, c->xwindow, motif_atom, motif_atom, 32, PropModeReplace,
                    (unsigned char *)&motif_hints, 5);

    Atom wm_state = XInternAtom(c->xdisplay, "_NET_WM_STATE", False);
    Atom wm_fs = XInternAtom(c->xdisplay, "_NET_WM_STATE_FULLSCREEN", False);
    Atom wm_above = XInternAtom(c->xdisplay, "_NET_WM_STATE_ABOVE", False);
    Atom states[2] = { wm_fs, wm_above };
    XChangeProperty(c->xdisplay, c->xwindow, wm_state, XA_ATOM, 32, PropModeReplace,
                    (unsigned char *)states, 2);

    XSizeHints sh;
    memset(&sh, 0, sizeof(sh));
    sh.flags = USPosition | USSize | PPosition | PSize;
    sh.x = c->output_rect.x;
    sh.y = c->output_rect.y;
    sh.width = c->output_rect.w;
    sh.height = c->output_rect.h;
    XSetWMNormalHints(c->xdisplay, c->xwindow, &sh);

    /* Hide cursor over video output. */
    char zero = 0;
    XColor black;
    memset(&black, 0, sizeof(black));
    Pixmap blank = XCreateBitmapFromData(c->xdisplay, c->xwindow, &zero, 1, 1);
    if (blank) {
        c->blank_cursor = XCreatePixmapCursor(c->xdisplay, blank, blank, &black, &black, 0, 0);
        XDefineCursor(c->xdisplay, c->xwindow, c->blank_cursor);
        XFreePixmap(c->xdisplay, blank);
    }

    XMapRaised(c->xdisplay, c->xwindow);
    XMoveResizeWindow(c->xdisplay, c->xwindow,
                      c->output_rect.x, c->output_rect.y,
                      (unsigned int)c->output_rect.w, (unsigned int)c->output_rect.h);
    XFlush(c->xdisplay);

    const EGLint ctx_attrs[] = {
        EGL_CONTEXT_CLIENT_VERSION, 2,
        EGL_NONE
    };
    c->egl_ctx = eglCreateContext(c->egl_dpy, cfg, EGL_NO_CONTEXT, ctx_attrs);
    if (c->egl_ctx == EGL_NO_CONTEXT) {
        fprintf(stderr, "screenbridge-compositor: eglCreateContext failed\n");
        return false;
    }

    c->egl_surf = eglCreateWindowSurface(c->egl_dpy, cfg, (EGLNativeWindowType)c->xwindow, NULL);
    if (c->egl_surf == EGL_NO_SURFACE) {
        fprintf(stderr, "screenbridge-compositor: eglCreateWindowSurface failed\n");
        return false;
    }

    if (!eglMakeCurrent(c->egl_dpy, c->egl_surf, c->egl_surf, c->egl_ctx)) {
        fprintf(stderr, "screenbridge-compositor: eglMakeCurrent failed\n");
        return false;
    }

    eglSwapInterval(c->egl_dpy, c->no_vsync ? 0 : 1);

    const char *gl_exts = (const char *)glGetString(GL_EXTENSIONS);
    if (!has_extension(gl_exts, "GL_OES_EGL_image_external")) {
        fprintf(stderr, "screenbridge-compositor: GL_OES_EGL_image_external unavailable\n");
        return false;
    }

    return init_gl_resources(c);
}

static EGLImageKHR import_layer_egl_image(
    Compositor *c,
    uint32_t width,
    uint32_t height,
    const SbDmabufLayer *layer,
    const SbDmabufObject *objects,
    uint8_t num_objects,
    const int *fds,
    bool with_yuv_hints,
    uint8_t color_space,
    uint8_t color_range) {
    if (!layer || layer->num_planes == 0 || layer->num_planes > SB_MAX_PLANES) {
        return EGL_NO_IMAGE_KHR;
    }

    static const EGLint kFdAttr[4] = {
        EGL_DMA_BUF_PLANE0_FD_EXT, EGL_DMA_BUF_PLANE1_FD_EXT,
        EGL_DMA_BUF_PLANE2_FD_EXT, EGL_DMA_BUF_PLANE3_FD_EXT
    };
    static const EGLint kOffAttr[4] = {
        EGL_DMA_BUF_PLANE0_OFFSET_EXT, EGL_DMA_BUF_PLANE1_OFFSET_EXT,
        EGL_DMA_BUF_PLANE2_OFFSET_EXT, EGL_DMA_BUF_PLANE3_OFFSET_EXT
    };
    static const EGLint kPitchAttr[4] = {
        EGL_DMA_BUF_PLANE0_PITCH_EXT, EGL_DMA_BUF_PLANE1_PITCH_EXT,
        EGL_DMA_BUF_PLANE2_PITCH_EXT, EGL_DMA_BUF_PLANE3_PITCH_EXT
    };
    static const EGLint kModLoAttr[4] = {
        EGL_DMA_BUF_PLANE0_MODIFIER_LO_EXT, EGL_DMA_BUF_PLANE1_MODIFIER_LO_EXT,
        EGL_DMA_BUF_PLANE2_MODIFIER_LO_EXT, EGL_DMA_BUF_PLANE3_MODIFIER_LO_EXT
    };
    static const EGLint kModHiAttr[4] = {
        EGL_DMA_BUF_PLANE0_MODIFIER_HI_EXT, EGL_DMA_BUF_PLANE1_MODIFIER_HI_EXT,
        EGL_DMA_BUF_PLANE2_MODIFIER_HI_EXT, EGL_DMA_BUF_PLANE3_MODIFIER_HI_EXT
    };

    EGLint attrs[64];
    int n = 0;
    attrs[n++] = EGL_LINUX_DRM_FOURCC_EXT;
    attrs[n++] = (EGLint)layer->drm_format;
    attrs[n++] = EGL_WIDTH;
    attrs[n++] = (EGLint)width;
    attrs[n++] = EGL_HEIGHT;
    attrs[n++] = (EGLint)height;

    if (with_yuv_hints) {
        EGLint cs = EGL_ITU_REC601_EXT;
        if (color_space == SB_CS_REC709) cs = EGL_ITU_REC709_EXT;
        else if (color_space == SB_CS_REC2020) cs = EGL_ITU_REC2020_EXT;
        attrs[n++] = EGL_YUV_COLOR_SPACE_HINT_EXT;
        attrs[n++] = cs;
        attrs[n++] = EGL_SAMPLE_RANGE_HINT_EXT;
        attrs[n++] = (color_range == SB_CR_FULL) ? EGL_YUV_FULL_RANGE_EXT : EGL_YUV_NARROW_RANGE_EXT;
    }

    for (uint32_t p = 0; p < layer->num_planes; ++p) {
        uint32_t obj_idx = layer->object_index[p];
        if (obj_idx >= num_objects || fds[obj_idx] < 0) {
            return EGL_NO_IMAGE_KHR;
        }
        attrs[n++] = kFdAttr[p];
        attrs[n++] = fds[obj_idx];
        attrs[n++] = kOffAttr[p];
        attrs[n++] = (EGLint)layer->offset[p];
        attrs[n++] = kPitchAttr[p];
        attrs[n++] = (EGLint)layer->pitch[p];
        if (c->has_dmabuf_modifiers && objects[obj_idx].modifier != DRM_FORMAT_MOD_INVALID) {
            attrs[n++] = kModLoAttr[p];
            attrs[n++] = (EGLint)(objects[obj_idx].modifier & 0xFFFFFFFFULL);
            attrs[n++] = kModHiAttr[p];
            attrs[n++] = (EGLint)(objects[obj_idx].modifier >> 32);
        }
    }
    attrs[n++] = EGL_NONE;

    return c->eglCreateImageKHR(c->egl_dpy, EGL_NO_CONTEXT, EGL_LINUX_DMA_BUF_EXT, NULL, attrs);
}

static bool import_frame_dmabuf(Compositor *c, int client_fd, const SbDmabufFrameMsg *msg, const int *fds, SlotImage *out) {
    memset(out, 0, sizeof(*out));
    out->client_fd = client_fd;
    out->frame_seq = msg->frame_seq;
    out->width = msg->width;
    out->height = msg->height;
    out->color_space = msg->color_space;
    out->color_range = msg->color_range;
    out->separate_layers = (msg->separate_layers != 0);

    if (msg->width == 0 || msg->height == 0 || msg->num_objects == 0 || msg->num_objects > SB_MAX_OBJECTS) {
        return false;
    }

    if (!out->separate_layers) {
        if (msg->num_layers < 1) return false;
        EGLImageKHR img = import_layer_egl_image(
            c, msg->width, msg->height, &msg->layers[0],
            msg->objects, msg->num_objects, fds, true, msg->color_space, msg->color_range);
        if (img == EGL_NO_IMAGE_KHR) {
            return false;
        }
        out->images[0] = img;
        out->num_images = 1;
        out->valid = true;
        return true;
    }

    /* Separate layers (e.g. NV12 Y=R8 + UV=GR88). */
    if (msg->num_layers < 2) return false;
    EGLImageKHR img_y = import_layer_egl_image(
        c, msg->width, msg->height, &msg->layers[0],
        msg->objects, msg->num_objects, fds, false, 0, 0);
    if (img_y == EGL_NO_IMAGE_KHR) return false;

    uint32_t uv_w = (msg->width + 1) / 2;
    uint32_t uv_h = (msg->height + 1) / 2;
    EGLImageKHR img_uv = import_layer_egl_image(
        c, uv_w, uv_h, &msg->layers[1],
        msg->objects, msg->num_objects, fds, false, 0, 0);
    if (img_uv == EGL_NO_IMAGE_KHR) {
        c->eglDestroyImageKHR(c->egl_dpy, img_y);
        return false;
    }

    out->images[0] = img_y;
    out->images[1] = img_uv;
    out->num_images = 2;
    out->valid = true;
    return true;
}

static void select_yuv_csc(uint8_t cs, uint8_t cr, float mat_col_major[9], float off[3]) {
    bool full = (cr == SB_CR_FULL);
    float y_scale = full ? 1.0f : (255.0f / 219.0f);
    float c_scale = full ? 1.0f : (255.0f / 224.0f);
    off[0] = full ? 0.0f : (16.0f / 255.0f);
    off[1] = 128.0f / 255.0f;
    off[2] = 128.0f / 255.0f;

    /* Standard Kr, Kb */
    float kr = 0.299f, kb = 0.114f; /* BT.601 */
    if (cs == SB_CS_REC709) {
        kr = 0.2126f; kb = 0.0722f;
    } else if (cs == SB_CS_REC2020) {
        kr = 0.2627f; kb = 0.0593f;
    }
    float kg = 1.0f - kr - kb;

    /* Row-major RGB = M * (YUV - off):
     * R = y_scale * Y + 0 * U + c_scale * 2*(1-kr) * V
     * G = y_scale * Y - c_scale * 2*kb*(1-kb)/kg * U - c_scale * 2*kr*(1-kr)/kg * V
     * B = y_scale * Y + c_scale * 2*(1-kb) * U + 0 * V
     * GLSL mat3 is column-major. */
    float rv = c_scale * 2.0f * (1.0f - kr);
    float gu = -c_scale * 2.0f * kb * (1.0f - kb) / kg;
    float gv = -c_scale * 2.0f * kr * (1.0f - kr) / kg;
    float bu = c_scale * 2.0f * (1.0f - kb);

    mat_col_major[0] = y_scale; mat_col_major[1] = y_scale; mat_col_major[2] = y_scale;
    mat_col_major[3] = 0.0f;    mat_col_major[4] = gu;      mat_col_major[5] = bu;
    mat_col_major[6] = rv;      mat_col_major[7] = gv;      mat_col_major[8] = 0.0f;
}

static void render_composite(Compositor *c) {
    /* Promote pending frames to current, keeping previous EGLImages alive until after swap. */
    SlotImage retired_imgs[SB_MAX_SLOTS];
    bool      first_presented[SB_MAX_SLOTS] = {false};
    int       first_fds[SB_MAX_SLOTS];
    memset(retired_imgs, 0, sizeof(retired_imgs));

    for (uint32_t s = 0; s < SB_MAX_SLOTS; ++s) {
        retired_imgs[s].client_fd = -1;
        first_fds[s] = -1;
        SlotState *slot = &c->slots[s];
        if (slot->pending.valid) {
            if (slot->current.valid) {
                retired_imgs[s] = slot->current;
            } else if (!slot->first_frame_acked) {
                first_presented[s] = true;
                first_fds[s] = slot->pending.client_fd;
                slot->first_frame_acked = true;
            }
            slot->current = slot->pending;
            memset(&slot->pending, 0, sizeof(slot->pending));
            slot->pending.client_fd = -1;
        }
    }

    glViewport(0, 0, c->output_rect.w, c->output_rect.h);
    glClear(GL_COLOR_BUFFER_BIT);

    glBindBuffer(GL_ARRAY_BUFFER, c->vbo);
    glEnableVertexAttribArray(0);
    glEnableVertexAttribArray(1);
    glVertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, sizeof(SbVertex), (void *)offsetof(SbVertex, x));
    glVertexAttribPointer(1, 2, GL_FLOAT, GL_FALSE, sizeof(SbVertex), (void *)offsetof(SbVertex, u));

    int log_w = 0, log_h = 0;
    sb_logical_dimensions(c->output_rect.w, c->output_rect.h, c->rotation_deg, &log_w, &log_h);

    for (uint32_t s = 0; s < SB_MAX_SLOTS; ++s) {
        SlotState *slot = &c->slots[s];
        if (!slot->current.valid) continue;

        SbRect target_log = slot->rect_configured
            ? slot->logical_rect
            : (SbRect){ 0, 0, log_w, log_h };
        SbRect fitted_log = sb_fit_aspect_rect((int)slot->current.width, (int)slot->current.height, target_log);
        SbRect gl_vp;
        if (!sb_logical_to_physical_rect(fitted_log, c->output_rect.w, c->output_rect.h, c->rotation_deg, NULL, &gl_vp)) {
            continue;
        }

        glViewport(gl_vp.x, gl_vp.y, gl_vp.w, gl_vp.h);

        if (!slot->current.separate_layers) {
            glUseProgram(c->prog_composed);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GL_TEXTURE_EXTERNAL_OES, slot->textures[0]);
            c->glEGLImageTargetTexture2DOES(GL_TEXTURE_EXTERNAL_OES, slot->current.images[0]);
            glUniform1i(c->u_composed_tex, 0);
        } else {
            float mat[9], off[3];
            select_yuv_csc(slot->current.color_space, slot->current.color_range, mat, off);
            glUseProgram(c->prog_nv12);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GL_TEXTURE_EXTERNAL_OES, slot->textures[0]);
            c->glEGLImageTargetTexture2DOES(GL_TEXTURE_EXTERNAL_OES, slot->current.images[0]);
            glUniform1i(c->u_nv12_tex_y, 0);

            glActiveTexture(GL_TEXTURE1);
            glBindTexture(GL_TEXTURE_EXTERNAL_OES, slot->textures[1]);
            c->glEGLImageTargetTexture2DOES(GL_TEXTURE_EXTERNAL_OES, slot->current.images[1]);
            glUniform1i(c->u_nv12_tex_uv, 1);

            glUniformMatrix3fv(c->u_nv12_yuv_mat, 1, GL_FALSE, mat);
            glUniform3fv(c->u_nv12_yuv_off, 1, off);
        }

        glDrawArrays(GL_TRIANGLES, 0, 6);
    }

    glDisableVertexAttribArray(0);
    glDisableVertexAttribArray(1);
    glBindBuffer(GL_ARRAY_BUFFER, 0);

    if (!eglSwapBuffers(c->egl_dpy, c->egl_surf)) {
        fprintf(stderr, "screenbridge-compositor: eglSwapBuffers failed (0x%x)\n", eglGetError());
        g_stop = 1;
    }

    /* Destroy previous EGLImages and notify workers so VA-API surfaces return to FFmpeg. */
    for (uint32_t s = 0; s < SB_MAX_SLOTS; ++s) {
        if (retired_imgs[s].valid) {
            int rfd = retired_imgs[s].client_fd;
            uint64_t rseq = retired_imgs[s].frame_seq;
            destroy_slot_image(c, &retired_imgs[s]);
            if (rfd >= 0 && rseq > 0) {
                send_ack(rfd, SB_ACK_PRESENTED, rseq);
            }
        } else if (first_presented[s] && first_fds[s] >= 0) {
            send_ack(first_fds[s], SB_ACK_PRESENTED, 0);
        }
    }

    c->dirty = false;
}

static void drop_client(Compositor *c, int idx) {
    int fd = c->clients[idx].fd;
    int slot_idx = c->clients[idx].slot;
    if (fd >= 0) {
        epoll_ctl(c->epoll_fd, EPOLL_CTL_DEL, fd, NULL);
        close(fd);
    }
    c->clients[idx].fd = -1;
    c->clients[idx].slot = -1;

    if (slot_idx >= 0 && slot_idx < (int)SB_MAX_SLOTS) {
        SlotState *slot = &c->slots[slot_idx];
        if (slot->client_fd == fd) {
            slot->client_fd = -1;
            slot->first_frame_acked = false;
            destroy_slot_image(c, &slot->pending);
            destroy_slot_image(c, &slot->current);
            c->dirty = true;
        }
    }
}

static void handle_client_msg(Compositor *c, int idx) {
    int fd = c->clients[idx].fd;
    uint8_t buf[sizeof(SbDmabufFrameMsg) + 64];
    struct iovec iov = { .iov_base = buf, .iov_len = sizeof(buf) };

    union {
        char buf[CMSG_SPACE(sizeof(int) * SB_MAX_OBJECTS)];
        struct cmsghdr align;
    } ctrl;
    memset(&ctrl, 0, sizeof(ctrl));

    struct msghdr mh;
    memset(&mh, 0, sizeof(mh));
    mh.msg_iov = &iov;
    mh.msg_iovlen = 1;
    mh.msg_control = ctrl.buf;
    mh.msg_controllen = sizeof(ctrl.buf);

    ssize_t n = recvmsg(fd, &mh, MSG_CMSG_CLOEXEC | MSG_DONTWAIT);
    if (n <= 0) {
        if (n < 0 && (errno == EAGAIN || errno == EWOULDBLOCK || errno == EINTR)) {
            return;
        }
        drop_client(c, idx);
        return;
    }

    int recv_fds[SB_MAX_OBJECTS] = { -1, -1, -1, -1 };
    int num_recv_fds = 0;
    for (struct cmsghdr *cm = CMSG_FIRSTHDR(&mh); cm != NULL; cm = CMSG_NXTHDR(&mh, cm)) {
        if (cm->cmsg_level == SOL_SOCKET && cm->cmsg_type == SCM_RIGHTS) {
            size_t data_len = cm->cmsg_len - CMSG_LEN(0);
            int count = (int)(data_len / sizeof(int));
            int *src = (int *)CMSG_DATA(cm);
            for (int i = 0; i < count; ++i) {
                if (num_recv_fds < (int)SB_MAX_OBJECTS) {
                    recv_fds[num_recv_fds++] = src[i];
                } else {
                    close(src[i]);
                }
            }
        }
    }

    if (mh.msg_flags & (MSG_TRUNC | MSG_CTRUNC)) {
        close_fds(recv_fds, num_recv_fds);
        send_ack(fd, SB_ACK_IMPORT_FAILED, 0);
        return;
    }

    if ((size_t)n == sizeof(SbDmabufHelloMsg)) {
        SbDmabufHelloMsg hello;
        memcpy(&hello, buf, sizeof(hello));
        close_fds(recv_fds, num_recv_fds);
        if (hello.magic != SB_DMABUF_MAGIC || hello.version != SB_DMABUF_VERSION ||
            hello.type != SB_MSG_HELLO || hello.slot >= SB_MAX_SLOTS) {
            send_ack(fd, SB_ACK_BAD_SLOT, 0);
            return;
        }
        c->clients[idx].slot = (int)hello.slot;
        SlotState *slot = &c->slots[hello.slot];
        if (slot->client_fd >= 0 && slot->client_fd != fd) {
            destroy_slot_image(c, &slot->pending);
            destroy_slot_image(c, &slot->current);
        }
        slot->client_fd = fd;
        slot->first_frame_acked = false;
        send_ack(fd, SB_ACK_OK, 0);
        return;
    }

    if ((size_t)n == sizeof(SbDmabufFrameMsg)) {
        SbDmabufFrameMsg frame;
        memcpy(&frame, buf, sizeof(frame));
        if (frame.magic != SB_DMABUF_MAGIC || frame.version != SB_DMABUF_VERSION ||
            frame.type != SB_MSG_FRAME || frame.slot >= SB_MAX_SLOTS ||
            c->clients[idx].slot != (int)frame.slot ||
            frame.num_objects == 0 || frame.num_objects > (uint8_t)num_recv_fds) {
            close_fds(recv_fds, num_recv_fds);
            send_ack(fd, SB_ACK_IMPORT_FAILED, frame.frame_seq);
            return;
        }

        SlotImage imported;
        bool ok = import_frame_dmabuf(c, fd, &frame, recv_fds, &imported);
        close_fds(recv_fds, num_recv_fds);
        if (!ok) {
            fprintf(stderr, "screenbridge-compositor: DMA-BUF EGLImage import failed on slot %u\n", frame.slot);
            send_ack(fd, SB_ACK_IMPORT_FAILED, frame.frame_seq);
            return;
        }

        SlotState *slot = &c->slots[frame.slot];
        /* If a previous unpresented pending frame was superseded before vsync, retire it immediately. */
        if (slot->pending.valid) {
            uint64_t superseded = slot->pending.frame_seq;
            int prev_fd = slot->pending.client_fd;
            destroy_slot_image(c, &slot->pending);
            if (prev_fd >= 0 && superseded > 0) {
                send_ack(prev_fd, SB_ACK_OK, superseded);
            }
        }
        slot->pending = imported;
        c->dirty = true;
        return;
    }

    close_fds(recv_fds, num_recv_fds);
}

static void handle_control_line(Compositor *c, const char *line) {
    unsigned int slot_idx = 0;
    int x = 0, y = 0, w = 0, h = 0, rot = 0;
    if (sscanf(line, "SLOT %u %d %d %d %d", &slot_idx, &x, &y, &w, &h) == 5) {
        if (slot_idx < SB_MAX_SLOTS && w > 0 && h > 0 && x >= 0 && y >= 0) {
            c->slots[slot_idx].rect_configured = true;
            c->slots[slot_idx].logical_rect = (SbRect){ x, y, w, h };
            c->dirty = true;
        }
        return;
    }
    if (sscanf(line, "CLEAR %u", &slot_idx) == 1) {
        if (slot_idx < SB_MAX_SLOTS) {
            SlotState *slot = &c->slots[slot_idx];
            slot->rect_configured = false;
            slot->first_frame_acked = false;
            destroy_slot_image(c, &slot->pending);
            destroy_slot_image(c, &slot->current);
            c->dirty = true;
        }
        return;
    }
    if (sscanf(line, "ROTATION %d", &rot) == 1) {
        if (rot == 0 || rot == 90 || rot == 180 || rot == 270) {
            c->rotation_deg = rot;
            update_quad_vbo(c);
            c->dirty = true;
        }
        return;
    }
    if (strcmp(line, "QUIT") == 0) {
        g_stop = 1;
    }
}

static void handle_stdin(Compositor *c) {
    char tmp[256];
    ssize_t n = read(STDIN_FILENO, tmp, sizeof(tmp));
    if (n <= 0) {
        if (n < 0 && (errno == EAGAIN || errno == EWOULDBLOCK || errno == EINTR)) {
            return;
        }
        g_stop = 1;
        return;
    }
    for (ssize_t i = 0; i < n; ++i) {
        if (tmp[i] == '\n') {
            c->stdin_buf[c->stdin_len] = '\0';
            if (c->stdin_len > 0 && c->stdin_buf[c->stdin_len - 1] == '\r') {
                c->stdin_buf[--c->stdin_len] = '\0';
            }
            handle_control_line(c, c->stdin_buf);
            c->stdin_len = 0;
        } else if (c->stdin_len + 1 < sizeof(c->stdin_buf)) {
            c->stdin_buf[c->stdin_len++] = tmp[i];
        }
    }
}

static bool init_socket(Compositor *c) {
    unlink(c->sock_path);
    c->listen_fd = socket(AF_UNIX, SOCK_SEQPACKET | SOCK_NONBLOCK | SOCK_CLOEXEC, 0);
    if (c->listen_fd < 0) {
        perror("socket");
        return false;
    }
    struct sockaddr_un addr;
    memset(&addr, 0, sizeof(addr));
    addr.sun_family = AF_UNIX;
    if (strlen(c->sock_path) >= sizeof(addr.sun_path)) {
        fprintf(stderr, "screenbridge-compositor: socket path too long\n");
        return false;
    }
    strcpy(addr.sun_path, c->sock_path);

    mode_t old_umask = umask(0177);
    int rc = bind(c->listen_fd, (struct sockaddr *)&addr, sizeof(addr));
    umask(old_umask);
    if (rc < 0) {
        perror("bind");
        return false;
    }
    chmod(c->sock_path, 0600);
    if (listen(c->listen_fd, MAX_CLIENTS) < 0) {
        perror("listen");
        return false;
    }
    return true;
}

static void accept_client(Compositor *c) {
    for (;;) {
        int cfd = accept4(c->listen_fd, NULL, NULL, SOCK_NONBLOCK | SOCK_CLOEXEC);
        if (cfd < 0) {
            if (errno == EAGAIN || errno == EWOULDBLOCK) break;
            if (errno == EINTR) continue;
            break;
        }
        int free_idx = -1;
        for (int i = 0; i < MAX_CLIENTS; ++i) {
            if (c->clients[i].fd < 0) {
                free_idx = i;
                break;
            }
        }
        if (free_idx < 0) {
            close(cfd);
            continue;
        }
        c->clients[free_idx].fd = cfd;
        c->clients[free_idx].slot = -1;
        struct epoll_event ev;
        memset(&ev, 0, sizeof(ev));
        ev.events = EPOLLIN;
        ev.data.fd = cfd;
        if (epoll_ctl(c->epoll_fd, EPOLL_CTL_ADD, cfd, &ev) < 0) {
            close(cfd);
            c->clients[free_idx].fd = -1;
        }
    }
}

static void cleanup(Compositor *c) {
    for (int i = 0; i < MAX_CLIENTS; ++i) {
        if (c->clients[i].fd >= 0) {
            close(c->clients[i].fd);
            c->clients[i].fd = -1;
        }
    }
    for (uint32_t s = 0; s < SB_MAX_SLOTS; ++s) {
        destroy_slot_image(c, &c->slots[s].pending);
        destroy_slot_image(c, &c->slots[s].current);
    }
    if (c->egl_dpy != EGL_NO_DISPLAY) {
        eglMakeCurrent(c->egl_dpy, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
        if (c->egl_surf != EGL_NO_SURFACE) eglDestroySurface(c->egl_dpy, c->egl_surf);
        if (c->egl_ctx != EGL_NO_CONTEXT) eglDestroyContext(c->egl_dpy, c->egl_ctx);
        eglTerminate(c->egl_dpy);
    }
    if (c->xdisplay) {
        if (c->blank_cursor) XFreeCursor(c->xdisplay, c->blank_cursor);
        if (c->xwindow) XDestroyWindow(c->xdisplay, c->xwindow);
        if (c->xcolormap) XFreeColormap(c->xdisplay, c->xcolormap);
        XCloseDisplay(c->xdisplay);
    }
    if (c->epoll_fd >= 0) close(c->epoll_fd);
    if (c->listen_fd >= 0) close(c->listen_fd);
    if (c->sock_path[0] != '\0') unlink(c->sock_path);
}

int main(int argc, char **argv) {
    Compositor comp;
    memset(&comp, 0, sizeof(comp));
    comp.listen_fd = -1;
    comp.epoll_fd = -1;
    for (int i = 0; i < MAX_CLIENTS; ++i) {
        comp.clients[i].fd = -1;
        comp.clients[i].slot = -1;
    }

    for (int i = 1; i < argc; ++i) {
        if (strcmp(argv[i], "--version") == 0) {
            puts("screenbridge-compositor 1");
            return 0;
        } else if (strcmp(argv[i], "--socket") == 0 && i + 1 < argc) {
            snprintf(comp.sock_path, sizeof(comp.sock_path), "%s", argv[++i]);
        } else if (strcmp(argv[i], "--output-rect") == 0 && i + 1 < argc) {
            if (sscanf(argv[++i], "%d,%d,%d,%d",
                       &comp.output_rect.x, &comp.output_rect.y,
                       &comp.output_rect.w, &comp.output_rect.h) != 4) {
                fprintf(stderr, "screenbridge-compositor: invalid --output-rect\n");
                return 2;
            }
        } else if (strcmp(argv[i], "--rotation") == 0 && i + 1 < argc) {
            comp.rotation_deg = atoi(argv[++i]);
        } else if (strcmp(argv[i], "--no-vsync") == 0) {
            comp.no_vsync = true;
        }
    }

    if (comp.sock_path[0] == '\0' || comp.output_rect.w <= 0 || comp.output_rect.h <= 0 ||
        (comp.rotation_deg != 0 && comp.rotation_deg != 90 && comp.rotation_deg != 180 && comp.rotation_deg != 270)) {
        fprintf(stderr, "Usage: screenbridge-compositor --socket PATH --output-rect X,Y,W,H --rotation 0|90|180|270 [--no-vsync]\n");
        return 2;
    }

    signal(SIGINT, handle_signal);
    signal(SIGTERM, handle_signal);
    signal(SIGPIPE, SIG_IGN);

    if (!init_x11_egl(&comp) || !init_socket(&comp)) {
        cleanup(&comp);
        return 1;
    }

    comp.epoll_fd = epoll_create1(EPOLL_CLOEXEC);
    if (comp.epoll_fd < 0) {
        perror("epoll_create1");
        cleanup(&comp);
        return 1;
    }

    int flags = fcntl(STDIN_FILENO, F_GETFL, 0);
    if (flags >= 0) fcntl(STDIN_FILENO, F_SETFL, flags | O_NONBLOCK);

    int xfd = ConnectionNumber(comp.xdisplay);
    int watch_fds[3] = { comp.listen_fd, STDIN_FILENO, xfd };
    for (int i = 0; i < 3; ++i) {
        struct epoll_event ev;
        memset(&ev, 0, sizeof(ev));
        ev.events = EPOLLIN;
        ev.data.fd = watch_fds[i];
        epoll_ctl(comp.epoll_fd, EPOLL_CTL_ADD, watch_fds[i], &ev);
    }

    /* Present initial clean black frame and announce readiness to receiver agent. */
    render_composite(&comp);
    printf("READY x11 %dx%d\n", comp.output_rect.w, comp.output_rect.h);
    fflush(stdout);

    struct epoll_event events[16];
    while (!g_stop) {
        /* Drain pending X11 events before waiting. */
        while (XPending(comp.xdisplay) > 0) {
            XEvent xev;
            XNextEvent(comp.xdisplay, &xev);
            if (xev.type == Expose) {
                comp.dirty = true;
            }
        }
        if (comp.dirty) {
            render_composite(&comp);
        }

        int n = epoll_wait(comp.epoll_fd, events, 16, 100);
        if (n < 0) {
            if (errno == EINTR) continue;
            break;
        }
        for (int i = 0; i < n; ++i) {
            int fd = events[i].data.fd;
            if (fd == comp.listen_fd) {
                accept_client(&comp);
            } else if (fd == STDIN_FILENO) {
                handle_stdin(&comp);
            } else if (fd == xfd) {
                while (XPending(comp.xdisplay) > 0) {
                    XEvent xev;
                    XNextEvent(comp.xdisplay, &xev);
                    if (xev.type == Expose) comp.dirty = true;
                }
            } else {
                for (int c_idx = 0; c_idx < MAX_CLIENTS; ++c_idx) {
                    if (comp.clients[c_idx].fd == fd) {
                        handle_client_msg(&comp, c_idx);
                        break;
                    }
                }
            }
        }
    }

    cleanup(&comp);
    return 0;
}

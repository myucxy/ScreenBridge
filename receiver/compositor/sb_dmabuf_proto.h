#ifndef SCREENBRIDGE_DMABUF_PROTO_H
#define SCREENBRIDGE_DMABUF_PROTO_H

#include <stdint.h>

/*
 * Private local Unix domain socket (SOCK_SEQPACKET, mode 0600) wire protocol
 * between headless moonlight-output VA-API workers and screenbridge-compositor.
 *
 * Zero-copy transport: workers export decoded VASurfaces via
 * vaExportSurfaceHandle(VA_SURFACE_ATTRIB_MEM_TYPE_DRM_PRIME_2) and pass the
 * resulting DMA-BUF file descriptors via SCM_RIGHTS alongside SbDmabufFrameMsg.
 */

#define SB_DMABUF_MAGIC   0x5342444Du /* "SBDM" */
#define SB_DMABUF_VERSION 1u

#define SB_MAX_SLOTS      4u
#define SB_MAX_OBJECTS    4u
#define SB_MAX_LAYERS     4u
#define SB_MAX_PLANES     4u

enum SbMsgType {
    SB_MSG_HELLO = 1,
    SB_MSG_FRAME = 2,
    SB_MSG_ACK   = 3,
};

enum SbAckStatus {
    SB_ACK_OK            = 0,
    SB_ACK_PRESENTED     = 1,
    SB_ACK_IMPORT_FAILED = 2,
    SB_ACK_BAD_SLOT      = 3,
};

enum SbColorSpace {
    SB_CS_REC601  = 0,
    SB_CS_REC709  = 1,
    SB_CS_REC2020 = 2,
};

enum SbColorRange {
    SB_CR_LIMITED = 0,
    SB_CR_FULL    = 1,
};

typedef struct SbDmabufObject {
    uint64_t modifier;
    uint32_t size;
    uint32_t reserved;
} SbDmabufObject;

typedef struct SbDmabufLayer {
    uint32_t drm_format;
    uint32_t num_planes;
    uint32_t object_index[SB_MAX_PLANES];
    uint32_t offset[SB_MAX_PLANES];
    uint32_t pitch[SB_MAX_PLANES];
} SbDmabufLayer;

typedef struct SbDmabufHelloMsg {
    uint32_t magic;
    uint32_t version;
    uint32_t type; /* SB_MSG_HELLO */
    uint32_t slot;
    uint32_t width;
    uint32_t height;
    uint8_t  separate_layers;
    uint8_t  color_space;
    uint8_t  color_range;
    uint8_t  reserved;
} SbDmabufHelloMsg;

typedef struct SbDmabufFrameMsg {
    uint32_t magic;
    uint32_t version;
    uint32_t type; /* SB_MSG_FRAME */
    uint32_t slot;
    uint64_t frame_seq;
    uint32_t width;
    uint32_t height;
    uint32_t drm_fourcc;
    uint8_t  separate_layers;
    uint8_t  color_space;
    uint8_t  color_range;
    uint8_t  num_objects;
    uint8_t  num_layers;
    uint8_t  reserved[3];
    uint32_t reserved2;
    SbDmabufObject objects[SB_MAX_OBJECTS];
    SbDmabufLayer  layers[SB_MAX_LAYERS];
} SbDmabufFrameMsg;

#if defined(__STDC_VERSION__) && __STDC_VERSION__ >= 201112L
_Static_assert(sizeof(SbDmabufObject) == 16, "SbDmabufObject ABI mismatch");
_Static_assert(sizeof(SbDmabufLayer) == 56, "SbDmabufLayer ABI mismatch");
_Static_assert(sizeof(SbDmabufHelloMsg) == 28, "SbDmabufHelloMsg ABI mismatch");
_Static_assert(sizeof(SbDmabufFrameMsg) == 336, "SbDmabufFrameMsg ABI mismatch");
#endif

typedef struct SbDmabufAckMsg {
    uint32_t magic;
    uint32_t version;
    uint32_t type;   /* SB_MSG_ACK */
    uint32_t status; /* enum SbAckStatus */
    uint64_t retired_seq;
} SbDmabufAckMsg;

#endif /* SCREENBRIDGE_DMABUF_PROTO_H */

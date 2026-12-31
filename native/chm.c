#include <mspack.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

// libmspack sees two virtual handles. It cannot create files or interpret a
// member name as a local path. The managed caller controls all output streams.
typedef int (*read_at)(int64_t, void*, int);
typedef int (*write_chunk)(void*, int);
typedef int (*visit_member)(int, const char*, int, int64_t);

struct context {
    struct mspack_system sys;
    int64_t length;
    read_at read;
    write_chunk write;
};

struct cursor {
    struct context* ctx;
    int64_t position;
    int writing;
};

static struct mspack_file* open_stream(struct mspack_system* system, const char* name, int mode) {
    if (mode != MSPACK_SYS_OPEN_READ && mode != MSPACK_SYS_OPEN_WRITE) return NULL;
    struct cursor* f = calloc(1, sizeof(*f));
    if (f) {
        f->ctx = (struct context*)system;
        f->writing = mode == MSPACK_SYS_OPEN_WRITE;
    }
    return (struct mspack_file*)f;
}
static void close_stream(struct mspack_file* file) {
    free(file);
}
static int read_stream(struct mspack_file* file, void* buffer, int size) {
    struct cursor* f = (struct cursor*)file;
    if (f->writing || size < 0) return -1;
    if (f->ctx->length - f->position < size) size = (int)(f->ctx->length - f->position);
    int n = f->ctx->read(f->position, buffer, size);
    if (n < 0 || n > size) return -1;
    f->position += n;
    return n;
}
static int write_stream(struct mspack_file* file, void* buffer, int size) {
    struct cursor* f = (struct cursor*)file;
    if (!f->writing || size < 0 || size > INT64_MAX - f->position || f->ctx->write(buffer, size) != size)
        return -1;
    f->position += size;
    return size;
}
static int seek_stream(struct mspack_file* file, off_t distance, int origin) {
    struct cursor* f = (struct cursor*)file;
    if (f->writing) return -1;
    int64_t start = origin == MSPACK_SYS_SEEK_START ? 0
                    : origin == MSPACK_SYS_SEEK_CUR ? f->position
                                                    : f->ctx->length;
    if (distance < -start || distance > f->ctx->length - start) return -1;
    f->position = start + distance;
    return 0;
}
static off_t tell_stream(struct mspack_file* file) {
    return ((struct cursor*)file)->position;
}
static void message(struct mspack_file* file, const char* format, ...) {}
static void* allocate(struct mspack_system* system, size_t bytes) {
    return bytes > (256u << 20) ? NULL : malloc(bytes);
}
static void copy(void* src, void* dst, size_t bytes) {
    memmove(dst, src, bytes);
}

__declspec(dllexport) int MoaChm(int64_t length, read_at read, write_chunk write, visit_member member) {
    _Static_assert(sizeof(off_t) == 8, "CHM requires 64-bit offsets");
    struct context ctx = {{open_stream, close_stream, read_stream, write_stream, seek_stream, tell_stream,
                           message, allocate, free, copy, NULL},
                          length,
                          read,
                          write};
    struct mschm_decompressor* dec = mspack_create_chm_decompressor(&ctx.sys);
    if (!dec) return -1;
    struct mschmd_header* chm = dec->open(dec, "input");
    int count = -1;
    if (chm && chm->length <= length && chm->length > 0 && dec->last_error(dec) == MSPACK_ERR_OK) {
        count = 0;
        for (struct mschmd_file* item = chm->files; item; item = item->next) {
            size_t size = item->filename ? strlen(item->filename) : 0;
            if (!size || size > 131072 || item->length < 0 || count == INT32_MAX) {
                count = -1;
                break;
            }
            int include = member(count++, item->filename, (int)size, item->length);
            if (include < 0 || (include && dec->extract(dec, item, "output") != MSPACK_ERR_OK)) {
                count = -1;
                break;
            }
        }
    }
    if (chm) dec->close(dec, chm);
    mspack_destroy_chm_decompressor(dec);
    return count;
}

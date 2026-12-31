// Build-time helper. Send the managed application over binary pipes so the
// packer works on both Windows and WSL with the same static Zstandard code.
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <zstd.h>
#ifdef _WIN32
#include <fcntl.h>
#include <io.h>
#endif

int main(void) {
#ifdef _WIN32
    _setmode(_fileno(stdin), _O_BINARY);
    _setmode(_fileno(stdout), _O_BINARY);
#endif
    uint32_t n;
    if (fread(&n, sizeof(n), 1, stdin) != 1 || !n || n > 64 * 1024 * 1024) return 1;
    size_t capacity = ZSTD_compressBound(n);
    void *data = malloc(n), *out = malloc(capacity);
    int status = 1;
    if (data && out && fread(data, 1, n, stdin) == n) {
        size_t encoded = ZSTD_compress(out, capacity, data, n, 19);
        if (!ZSTD_isError(encoded) && fwrite(out, 1, encoded, stdout) == encoded && fflush(stdout) == 0)
            status = 0;
    }
    free(data);
    free(out);
    return status;
}

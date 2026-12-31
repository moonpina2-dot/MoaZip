#include "public/lha_decoder.h"

// Only the compressed bytes cross this boundary. All filenames, ranges and
// checksums are handled by the same reader used for other block formats.
__declspec(dllexport) LHADecoder* MoaPmaOpen(int method, LHADecoderCallback read, uint64_t size) {
    if (method != 1 && method != 2) return NULL;
    const LHADecoderType* type = lha_decoder_for_name(method == 1 ? "-pm1-" : "-pm2-");
    return type ? lha_decoder_new(type, read, NULL, size) : NULL;
}

__declspec(dllexport) int MoaPmaRead(LHADecoder* decoder, void* buffer, int size) {
    return (int)lha_decoder_read(decoder, buffer, (size_t)size);
}

__declspec(dllexport) void MoaPmaFree(LHADecoder* decoder) {
    lha_decoder_free(decoder);
}

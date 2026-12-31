#include "blake2b.h"
#include "blake2s.h"
#include "sha3.h"
#include "whirlpool.h"

// PEA 1.x checksums that are unavailable in the Windows .NET Framework.
typedef union {
    blake2s_ctx s;
    blake2b_ctx b;
    sha3_ctx sha3;
    whirlpool_ctx whirlpool;
} PeaChecksum;

_Static_assert(sizeof(PeaChecksum) <= 512, "Unexpected PEA checksum context size");

__declspec(dllexport) int MoaPeaChecksum(int kind, PeaChecksum* state, unsigned char* bytes, int length) {
    if (!state) return 0;
    if (!bytes) {
        switch (kind) {
        case 21:
            rhash_whirlpool_init(&state->whirlpool);
            break;
        case 22:
            rhash_sha3_256_init(&state->sha3);
            break;
        case 23:
            rhash_sha3_512_init(&state->sha3);
            break;
        case 24:
            rhash_blake2s_init(&state->s);
            break;
        case 25:
            rhash_blake2b_init(&state->b);
            break;
        default:
            return 0;
        }
    } else if (length < 0) {
        switch (kind) {
        case 21:
            rhash_whirlpool_final(&state->whirlpool, bytes);
            break;
        case 22:
        case 23:
            rhash_sha3_final(&state->sha3, bytes);
            break;
        case 24:
            rhash_blake2s_final(&state->s, bytes);
            break;
        case 25:
            rhash_blake2b_final(&state->b, bytes);
            break;
        default:
            return 0;
        }
    } else {
        switch (kind) {
        case 21:
            rhash_whirlpool_update(&state->whirlpool, bytes, length);
            break;
        case 22:
        case 23:
            rhash_sha3_update(&state->sha3, bytes, length);
            break;
        case 24:
            rhash_blake2s_update(&state->s, bytes, length);
            break;
        case 25:
            rhash_blake2b_update(&state->b, bytes, length);
            break;
        default:
            return 0;
        }
    }
    return 1;
}

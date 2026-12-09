#include <stddef.h>
#include <stdint.h>
#include <webp/decode.h>

__declspec(dllexport) int secret_webp_size(const uint8_t* input, size_t length,
                                          int* width, int* height)
{
    return WebPGetInfo(input, length, width, height);
}

__declspec(dllexport) int secret_webp_pixels(const uint8_t* input, size_t length,
                                            uint8_t* pixels, size_t capacity, int stride)
{
    return WebPDecodeBGRAInto(input, length, pixels, capacity, stride) != NULL;
}

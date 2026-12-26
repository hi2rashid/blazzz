// The one function Blazzz needs from Jpegli (https://github.com/google/jpegli), as a small library without
// dependencies. Build it with build.sh.
#include <csetjmp>
#include <cstddef>
#include <cstdint>
#include <cstdlib>
#include <cstring>

#include "lib/jpegli/encode.h"

#ifdef _WIN32
#define EXPORT extern "C" __declspec(dllexport)
#else
#define EXPORT extern "C" __attribute__((visibility("default")))
#endif

namespace {

struct ErrorManager {
  jpeg_error_mgr base;
  jmp_buf back;
  char* message;
};

void Fail(j_common_ptr cinfo) {
  ErrorManager* error = reinterpret_cast<ErrorManager*>(cinfo->err);
  char text[JMSG_LENGTH_MAX] = {};
  (*cinfo->err->format_message)(cinfo, text);
  strncpy(error->message, text, JMSG_LENGTH_MAX - 1);
  longjmp(error->back, 1);
}

void Quiet(j_common_ptr) {}

}  // namespace

// Compresses 8-bit pixels (channels: 3 for red, green, blue; 1 for gray) into a JPEG without any metadata.
// distance: 1.0 looks the same as the original, higher is smaller. h and v: how much coarser colour is stored than
// brightness (2 and 2 is 4:2:0). The JPEG goes to *out, to be given back to blazzz_jpegli_free. Returns 1 when it
// worked; else 0, with the reason in message, which must have room for JMSG_LENGTH_MAX (200) characters.
EXPORT int blazzz_jpegli_encode(const uint8_t* pixels, uint32_t width, uint32_t height, int channels, float distance,
                                int h, int v, uint8_t** out, size_t* out_size, char* message) {
  jpeg_compress_struct cinfo = {};
  ErrorManager error = {};
  unsigned char* volatile buffer = nullptr;
  unsigned long size = 0;
  message[0] = 0;
  *out = nullptr;
  *out_size = 0;
  error.message = message;
  cinfo.err = jpegli_std_error(&error.base);
  error.base.error_exit = Fail;
  error.base.output_message = Quiet;
  if (setjmp(error.back)) {
    jpegli_destroy_compress(&cinfo);
    free(buffer);
    return 0;
  }

  jpegli_create_compress(&cinfo);
  jpegli_mem_dest(&cinfo, const_cast<unsigned char**>(&buffer), &size);
  cinfo.image_width = width;
  cinfo.image_height = height;
  cinfo.input_components = channels;
  cinfo.in_color_space = channels == 1 ? JCS_GRAYSCALE : JCS_RGB;
  jpegli_set_defaults(&cinfo);
  if (channels == 3) {
    cinfo.comp_info[0].h_samp_factor = h;
    cinfo.comp_info[0].v_samp_factor = v;
  }

  jpegli_set_distance(&cinfo, distance, TRUE);
  jpegli_set_progressive_level(&cinfo, 2);
  cinfo.optimize_coding = TRUE;
  jpegli_start_compress(&cinfo, TRUE);
  const size_t stride = static_cast<size_t>(width) * channels;
  while (cinfo.next_scanline < height) {
    JSAMPROW row = const_cast<JSAMPROW>(pixels + cinfo.next_scanline * stride);
    jpegli_write_scanlines(&cinfo, &row, 1);
  }

  jpegli_finish_compress(&cinfo);
  jpegli_destroy_compress(&cinfo);
  *out = buffer;
  *out_size = size;
  return 1;
}

EXPORT void blazzz_jpegli_free(uint8_t* jpeg) { free(jpeg); }

#!/bin/bash
# Builds blazzz_jpegli for Windows and Linux into win-x64 and linux-x64 (both are in the repository, so this is only
# needed to update Jpegli). Needs git, cmake, ninja and Zig as the compiler: pip install ziglang
set -e
COMMIT=c7d342c25d3587ac0110c915989ad94f414b6c8d
here=$(cd "$(dirname "$0")" && pwd)
work=${WORK:-$(mktemp -d)}
zig=${ZIG:-"python3 -m ziglang"}

if [ ! -d "$work/jpegli" ]; then
  git init -q "$work/jpegli"
  git -C "$work/jpegli" fetch -q --depth 1 https://github.com/google/jpegli "$COMMIT"
  git -C "$work/jpegli" checkout -q FETCH_HEAD
  git -C "$work/jpegli" submodule update -q --init --depth 1 third_party/highway third_party/skcms third_party/libjpeg-turbo third_party/lcms
fi

build() { # folder, system, target, file
  mkdir -p "$work/$1" "$here/$1"
  for tool in cc c++ ar ranlib; do
    case $tool in cc | c++) target="-target $3 -mcpu=x86_64" ;; *) target= ;; esac
    printf '#!/bin/bash\nexec %s %s %s "$@"\n' "$zig" "$tool" "$target" > "$work/$1/$tool"
    chmod +x "$work/$1/$tool"
  done
  cmake -G Ninja -S "$here" -B "$work/$1/build" -DJPEGLI_SOURCE="$work/jpegli" -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_SYSTEM_NAME="$2" -DCMAKE_SYSTEM_PROCESSOR=x86_64 \
    -DCMAKE_C_COMPILER="$work/$1/cc" -DCMAKE_CXX_COMPILER="$work/$1/c++" -DCMAKE_AR="$work/$1/ar" -DCMAKE_RANLIB="$work/$1/ranlib" \
    -DCMAKE_SHARED_LINKER_FLAGS=-s
  ninja -C "$work/$1/build" blazzz_jpegli
  cp "$work/$1/build/$4" "$here/$1/"
}

build linux-x64 Linux x86_64-linux-gnu.2.17 blazzz_jpegli.so
build win-x64 Windows x86_64-windows-gnu blazzz_jpegli.dll

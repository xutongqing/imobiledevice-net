#!/usr/bin/env bash
# Run in the native shell on Unix and in MSYS2 on Windows.
set -euo pipefail
# libplist and its peers use this optional override in git-version-gen.
# Never stamp third-party libraries with the SDK's release version.
unset RELEASE_VERSION
rid=${1:?expected a runtime identifier}
PREFIX="$PWD/native-build/$rid"
SRC="$PWD/native-src"
mkdir -p "$PREFIX" "$SRC"

export PKG_CONFIG_PATH="$PREFIX/lib/pkgconfig"
export CPPFLAGS="-I$PREFIX/include"
case "$rid" in
  linux-x64)
    export LDFLAGS="-L$PREFIX/lib -Wl,-rpath,\$ORIGIN"
    NPROC=$(nproc)
    ;;
  win-x64)
    export PKG_CONFIG_PATH="$PREFIX/lib/pkgconfig:/mingw64/lib/pkgconfig"
    export LDFLAGS="-L$PREFIX/lib"
    export PATH="$PREFIX/bin:$PATH"
    NPROC=$(nproc)
    ;;
  osx-arm64)
    export MACOSX_DEPLOYMENT_TARGET=15.0
    OPENSSL_PREFIX="$PWD/native-build/openssl"
    bash steps/macos-openssl.sh "$OPENSSL_PREFIX"
    SDK=$(xcrun --show-sdk-path)
    export PKG_CONFIG_PATH="$PREFIX/lib/pkgconfig:$OPENSSL_PREFIX/lib/pkgconfig"
    export CPPFLAGS="-I$PREFIX/include -I$OPENSSL_PREFIX/include"
    export LDFLAGS="-L$PREFIX/lib -L$OPENSSL_PREFIX/lib -Wl,-rpath,@loader_path"
    export libcurl_CFLAGS="-I$SDK/usr/include"
    export libcurl_LIBS="-lcurl"
    export libxml2_CFLAGS="-I$SDK/usr/include/libxml2"
    export libxml2_LIBS="-lxml2"
    NPROC=$(sysctl -n hw.ncpu)
    ;;
  *) echo "Unknown runtime: $rid" >&2; exit 1 ;;
esac

build_repo() {
  local name="$1"
  shift
  echo "=== Building $name ==="
  git clone --depth 1 "https://github.com/libimobiledevice/${name}.git" "$SRC/$name"
  pushd "$SRC/$name"
  ./autogen.sh --prefix="$PREFIX" --disable-static --enable-shared "$@"
  make -j"$NPROC"
  make install
  popd
}

build_repo libplist --without-cython
build_repo libimobiledevice-glue
build_repo libusbmuxd
build_repo libtatsu
build_repo libimobiledevice --without-cython
build_repo libirecovery
build_repo libideviceactivation

case "$rid" in
  linux-x64)
    STAGE="$PWD/artifacts/libimobiledevice/$rid/lib"
    STAGE_BIN="$PWD/artifacts/libimobiledevice/$rid/bin"
    mkdir -p "$STAGE" "$STAGE_BIN"
    for f in "$PREFIX"/lib/*.so.[0-9] "$PREFIX"/lib/*.so.[0-9][0-9]; do
      [ -e "$f" ] || continue
      base=$(basename "$f")
      [[ "$base" == libplist++* ]] && continue
      cp -L "$f" "$STAGE/$base"
    done
    for f in "$PREFIX"/bin/*; do
      [ -f "$f" ] && [ -x "$f" ] || continue
      cp -L "$f" "$STAGE_BIN/$(basename "$f")"
    done
    for f in "$STAGE"/*.so* "$STAGE_BIN"/*; do
      [ -f "$f" ] || continue
      # The ZIP keeps bin/ and lib/ separate. NuGet flattens both into native/.
      patchelf --set-rpath '$ORIGIN:$ORIGIN/../lib' "$f"
    done
    ls -la "$STAGE" "$STAGE_BIN"
    "$STAGE_BIN/idevice_id" --version
    "$STAGE_BIN/ideviceimagemounter" --version
    ;;
  win-x64)
    STAGE="$PWD/artifacts/libimobiledevice/$rid/bin"
    mkdir -p "$STAGE"
    cp -f "$PREFIX"/bin/*.dll "$STAGE/"
    cp -f "$PREFIX"/bin/*.exe "$STAGE/"

    # Collect transitive MinGW64 runtime DLL dependencies (for both DLLs and CLI tools)
    for pass in 1 2 3; do
      for bin in "$STAGE"/*.dll "$STAGE"/*.exe; do
        [ -f "$bin" ] || continue
        ldd "$bin" | awk '/\/mingw64\/bin\// { print $3 }' | while read -r dep; do
          [ -f "$dep" ] && cp -n "$dep" "$STAGE/" || true
        done
      done
    done

    ls -la "$STAGE"
    "$STAGE/idevice_id.exe" --version
    "$STAGE/ideviceimagemounter.exe" --version
    ;;
  osx-arm64)
    STAGE="$PWD/artifacts/libimobiledevice/$rid/lib"
    STAGE_BIN="$PWD/artifacts/libimobiledevice/$rid/bin"
    mkdir -p "$STAGE" "$STAGE_BIN"

    for f in "$PREFIX"/lib/*.[0-9].dylib "$PREFIX"/lib/*.[0-9][0-9].dylib; do
      [ -e "$f" ] || continue
      base=$(basename "$f")
      [[ "$base" == libplist++* ]] && continue
      cp -L "$f" "$STAGE/$base"
    done
    cp -L "$OPENSSL_PREFIX/lib/libssl.3.dylib" "$STAGE/libssl.3.dylib"
    cp -L "$OPENSSL_PREFIX/lib/libcrypto.3.dylib" "$STAGE/libcrypto.3.dylib"

    for f in "$PREFIX"/bin/*; do
      [ -f "$f" ] && [ -x "$f" ] || continue
      cp -L "$f" "$STAGE_BIN/$(basename "$f")"
    done

    # Rewrite install names to @rpath and ad-hoc re-sign for Apple Silicon relocatability
    for f in "$STAGE"/*.dylib "$STAGE_BIN"/*; do
      [ -f "$f" ] || continue
      chmod u+w "$f"
      base=$(basename "$f")
      if [[ "$f" == *.dylib ]]; then
        install_name_tool -id "@rpath/$base" "$f"
      fi
      install_name_tool -add_rpath "@loader_path" "$f" 2>/dev/null || true
      if [[ "$f" == "$STAGE_BIN/"* ]]; then
        install_name_tool -add_rpath "@loader_path/../lib" "$f" 2>/dev/null || true
      fi
      otool -L "$f" | tail -n +2 | awk '{print $1}' | while read -r dep; do
        case "$dep" in
          "$PREFIX"/*|"$OPENSSL_PREFIX"/*|/opt/homebrew/*)
            dep_base=$(basename "$dep")
            if [ -f "$STAGE/$dep_base" ]; then
              install_name_tool -change "$dep" "@rpath/$dep_base" "$f"
            fi
            ;;
        esac
      done
      codesign --force --sign - "$f"
    done

    ls -la "$STAGE" "$STAGE_BIN"
    "$STAGE_BIN/idevice_id" --version
    "$STAGE_BIN/ideviceimagemounter" --version
    ;;
esac

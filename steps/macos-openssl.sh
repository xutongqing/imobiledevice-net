#!/usr/bin/env bash
# Homebrew's bottle targets the host OS. Build the bundled libraries with our
# deployment target instead, using the release archive and published SHA-256.
set -euo pipefail
: "${MACOSX_DEPLOYMENT_TARGET:?missing deployment target}"
prefix=$1
version=3.5.10
checksum=809c73022dfbda5dc7c6c6908cb838d59cbbace61c02f4e6b5cbf0b3c456ca03
url="https://github.com/openssl/openssl/releases/download/openssl-$version/openssl-$version.tar.gz"
mkdir -p native-src/openssl
cd native-src/openssl
curl -fsSL --retry 3 "$url" -o source.tar.gz
echo "$checksum  source.tar.gz" | shasum -a 256 -c -
tar -xzf source.tar.gz --strip-components=1
printf '%s\n' "$url" > source-url.txt
./Configure darwin64-arm64-cc shared no-tests no-docs --prefix="$prefix"
make -s -j"$(sysctl -n hw.ncpu)" build_sw
make -s install_sw
"$prefix/bin/openssl" version

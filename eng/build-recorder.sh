#!/usr/bin/env bash
# Builds the call recorder (M67, D59; src/Codalus.Recorder, Rust) for this machine into .work/recorder/release, where
# the tests find it (RecorderTests.Library in tests/Codalus.Debugging.Tests). It needs cargo: the CI runners have it, and
# locally rustup installs it (https://rustup.rs). The crate uses the standard library only, and Cargo.lock is
# committed, so the build is --locked and fetches nothing.
# Usage: eng/build-recorder.sh
set -euo pipefail
cd "$(dirname "$0")/.."
if ! command -v cargo > /dev/null 2>&1; then
  [[ -x "$HOME/.cargo/bin/cargo" ]] && export PATH="$HOME/.cargo/bin:$PATH"
fi
if ! command -v cargo > /dev/null 2>&1; then
  echo "cargo was not found: install Rust (https://rustup.rs) to build the call recorder." >&2
  exit 1
fi
export CARGO_TARGET_DIR="$PWD/.work/recorder"
# Warnings are errors, as in the .NET build; clippy's too, and rustfmt's layout, where the toolchain has them.
export RUSTFLAGS="${RUSTFLAGS:-} -D warnings"
manifest=src/Codalus.Recorder/Cargo.toml
if cargo fmt --version > /dev/null 2>&1; then
  cargo fmt --check --manifest-path "$manifest"
fi
if cargo clippy --version > /dev/null 2>&1; then
  cargo clippy --release --locked --manifest-path "$manifest" -- -D warnings
fi
# The recorder's own tests (the signature reader).
cargo test --locked --manifest-path "$manifest" --quiet
cargo build --release --locked --manifest-path "$manifest"
case "$(uname -s)" in
  Darwin) library=libcodalus_recorder.dylib ;;
  MINGW* | MSYS* | CYGWIN*) library=codalus_recorder.dll ;;
  *) library=libcodalus_recorder.so ;;
esac
echo "The call recorder: $CARGO_TARGET_DIR/release/$library"

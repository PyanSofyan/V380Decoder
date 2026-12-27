#!/bin/sh
# Keep the public entry point small; the transaction logic is tested separately.
set -eu
exec python3 "$(dirname "$0")/recreate_v380.py" "$@"

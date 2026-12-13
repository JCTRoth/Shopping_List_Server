#!/usr/bin/env bash
set -euo pipefail

# Run the high-level deployment suites one after another.
#
# Each suite starts and tears down its own isolated stack. The Docker suite
# always runs first, so the k3s suite can rely on a working image build
# toolchain when it needs to push its e2e image. The k3s cluster daemon is
# shared infrastructure and is never stopped by either suite.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

echo "════════════════════════════════════════════════════════════"
echo " 1/2  Full Docker Compose end-to-end"
echo "════════════════════════════════════════════════════════════"
bash "$SCRIPT_DIR/e2e-docker.sh"

echo ""
echo "════════════════════════════════════════════════════════════"
echo " 2/2  Full k3s end-to-end"
echo "════════════════════════════════════════════════════════════"
bash "$SCRIPT_DIR/e2e-k3s.sh"

echo ""
echo "✅ All high-level deployment suites passed"

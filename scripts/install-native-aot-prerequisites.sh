#!/usr/bin/env bash
set -euo pipefail

# Retry individual downloads within apt, leaving installation failures fatal.
options=(-o Acquire::Retries=2 -o Acquire::http::Timeout=30 -o Acquire::https::Timeout=30)
sudo apt-get "${options[@]}" update
sudo apt-get "${options[@]}" install -y clang zlib1g-dev

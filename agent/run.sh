#!/bin/bash
set -e
cd "$(dirname "$0")"

# Creates/updates .venv only when requirements.txt changes; safe with concurrent starts.
python3 -I ../tools/ensure_venv.py

source .venv/bin/activate
exec python agent.py

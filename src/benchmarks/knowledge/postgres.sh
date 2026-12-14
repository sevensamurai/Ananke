#!/usr/bin/env bash
# Postgres with pgvector for the harness's --store postgres, as a Docker Compose project; nothing is kept on down.
# The project's name and port come from COMPOSE_PROJECT_NAME and DEVENV_PORT when they are set, else
# knowledge-bench on 55432.
#   bash postgres.sh up     start it (waits until it is ready) and print the line that points the harness at it
#   bash postgres.sh env    print that line again
#   bash postgres.sh down   remove it and its data
set -euo pipefail
cd "$(dirname "$0")"
export COMPOSE_PROJECT_NAME="${COMPOSE_PROJECT_NAME:-knowledge-bench}" DEVENV_PORT="${DEVENV_PORT:-55432}"
compose=(docker compose -f postgres.compose.yml)
line="export KNOWLEDGE_BENCH_POSTGRES='Host=127.0.0.1;Port=$DEVENV_PORT;Username=bench;Password=bench;Database=bench'"
case "${1:-}" in
  up) "${compose[@]}" up -d --wait >&2; echo "$line" ;;
  env) echo "$line" ;;
  down) "${compose[@]}" down -v ;;
  *) echo "usage: postgres.sh up|env|down" >&2; exit 2 ;;
esac

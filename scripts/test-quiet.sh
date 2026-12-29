#!/usr/bin/env bash
# Tests with failures and the summary only.
#   scripts/test-quiet.sh [unit|integration|scripts|all] [dotnet test filter]     default: unit
# "integration" needs Docker (Testcontainers). "all" builds once, then runs the suites side by side.
set -uo pipefail
cd "$(dirname "$0")/.."
WHAT="${1:-unit}"; FILTER="${2:-}"
P=MyHub.VideoHosting
LOGS="$(mktemp -d)"; trap 'rm -rf "$LOGS"' EXIT

suite() { # <name> <project> [extra dotnet args]
  local name=$1 project=$2; shift 2
  if dotnet test "$project" --nologo -v q --blame-hang --blame-hang-timeout 5m "$@" ${FILTER:+--filter "$FILTER"} > "$LOGS/$name" 2>&1; then
    grep -E '^(Passed|Skipped)!|No test matches' "$LOGS/$name"
  else
    grep -vE ': warning |^\s*$|^Test run for|^A total of' "$LOGS/$name"; return 1
  fi
}
scripts() {
  if node --test scripts/tests/ provisioning/tests/ > "$LOGS/scripts" 2>&1; then grep -E '^(#|ℹ) (pass|fail) ' "$LOGS/scripts"
  else cat "$LOGS/scripts"; return 1; fi
}

case "$WHAT" in
  unit) suite unit "$P.Tests" ;;
  integration) suite integration "$P.IntegrationTests" ;;
  scripts) scripts ;;
  all)
    dotnet build "$P.sln" --nologo -v q -clp:ErrorsOnly > "$LOGS/build" 2>&1 || { cat "$LOGS/build"; exit 1; }
    pids=(); code=0
    suite unit "$P.Tests" --no-build & pids+=($!)
    suite integration "$P.IntegrationTests" --no-build & pids+=($!)
    scripts & pids+=($!)
    for pid in "${pids[@]}"; do wait "$pid" || code=1; done
    exit "$code" ;;
  *) sed -n 2,4p "$0"; exit 2 ;;
esac

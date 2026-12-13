#!/usr/bin/env bash

set -euo pipefail

repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
configuration="${CONFIGURATION:-Debug}"
action="${1:-help}"

usage() {
    echo 'Usage: ./make.sh {build|test|format|pack|clean|help} [arguments]'
    echo 'Set CONFIGURATION=Release to override the default Debug configuration.'
}

case "$action" in
    build|test|clean)
        shift
        cd "$repo_root"
        exec dotnet "$action" ManagedPipeWire.slnx --configuration "$configuration" "$@"
        ;;
    pack)
        shift
        cd "$repo_root"
        exec dotnet pack src/ManagedPipeWire/ManagedPipeWire.csproj --configuration "$configuration" "$@"
        ;;
    format)
        shift
        cd "$repo_root"
        exec dotnet format whitespace ManagedPipeWire.slnx "$@"
        ;;
    help|-h|--help)
        usage
        ;;
    *)
        usage >&2
        exit 2
        ;;
esac

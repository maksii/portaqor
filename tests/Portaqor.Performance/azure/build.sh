#!/usr/bin/env bash
# Builds and pushes the image of the lab on Azure: bash build.sh <registry name>. Prints the image tagged with the short commit ID.
set -euo pipefail
export MSYS_NO_PATHCONV=1
here=$(cd "$(dirname "$0")" && pwd)
command -v cygpath > /dev/null && here=$(cygpath -m "$here")
context=$(mktemp -d)
command -v cygpath > /dev/null && context=$(cygpath -m "$context")
trap 'rm -rf "$context"' EXIT
dotnet publish "$here/.." -c Release -o "$context/app" --nologo -v quiet
image=$1.azurecr.io/portaqor-perf:$(git -C "$here" rev-parse --short HEAD)
docker build --quiet --pull -f "$here/Dockerfile" -t "$image" "$context"
az acr login --name "$1" > /dev/null
docker push --quiet "$image"
echo "$image"

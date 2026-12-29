#!/usr/bin/env bash
#
# Installs the packages of the corpus, i.e. of what is bundled and executed by the
# CorpusTests: a spread of real npm packages (CommonJS and ES modules, barrels, JSX, modern
# TypeScript) and some applications that are built with them.
#
# The sources are in ./corpus together with lock files, so that everybody tests the same
# versions. The packages are not committed. As long as they are missing, `dotnet test`
# reports these tests as skipped; with NETPACK_CORPUS_REQUIRED=1 (as in CI) they fail.
#
# Usage:  ./corpus.sh            # nothing happens if everything is up to date
#
# To update a package, change its version in package.json, run `npm install` (or `pnpm
# install`) in that directory, and commit the lock file.

set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)/corpus"
PNPM="pnpm@10.15.1"

# install <directory> <lock file> <command...>
install() {
  local directory="$1" lock="$1/$2" stamp="$1/node_modules/.corpus"
  shift 2

  if cmp -s "$lock" "$stamp"; then
    echo "$directory is up to date."
    return
  fi

  echo "Installing the packages in $directory ..."
  rm -f "$stamp"
  (cd "$directory" && "$@")
  # Only written if that worked. It tells the tests that the packages are there.
  cp "$lock" "$stamp"
}

install "$ROOT" package-lock.json npm ci --no-audit --no-fund --loglevel=error
install "$ROOT/svelte4" package-lock.json npm ci --no-audit --no-fund --loglevel=error
install "$ROOT/angular" package-lock.json npm ci --no-audit --no-fund --loglevel=error
install "$ROOT/pnpm" pnpm-lock.yaml npx --yes "$PNPM" install --frozen-lockfile --ignore-workspace

echo
echo "Run the tests with:  dotnet test src/NetPack.Tests/NetPack.Tests.csproj --filter Category=Corpus"

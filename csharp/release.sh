#!/bin/bash
# Выпуск: собирает .exe и кладёт его в ветку updates, откуда программа обновляется сама.
set -euo pipefail
cd "$(dirname "$0")/src"
src=$PWD
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' App/App.csproj)
[ -z "$(git status --porcelain .)" ] || { echo "Сначала сохраните изменения в git"; exit 1; }
dotnet test Tests -v q
out=$(mktemp -d)
dotnet publish App -c Release -p:PublishSingleFile=true -p:DebugType=none -o "$out" -v q
work=$(mktemp -d)
trap 'cd "$src"; git worktree remove --force "$work"; git branch -q -D updates-new 2>/dev/null || true' EXIT
if git fetch -q origin updates 2>/dev/null; then git worktree add -q --detach "$work" FETCH_HEAD
else git worktree add -q --detach "$work" && git -C "$work" switch -q --orphan updates-new; fi
cd "$work"
grep -q "\"version\":\"$version\"" update.json 2>/dev/null && { echo "Версия $version уже выпущена"; exit 1; }
git rm -q --ignore-unmatch 'TelegramForwarder-*.exe'
file="TelegramForwarder-$version.exe"
cp "$out/TelegramForwarder.exe" "$file"
echo "{\"version\":\"$version\",\"file\":\"$file\",\"sha256\":\"$(sha256sum "$file" | cut -d' ' -f1)\"}" > update.json
echo '*.exe binary' > .gitattributes
git add -f "$file" update.json .gitattributes
git commit -q -m "Версия $version"
git push -q origin HEAD:refs/heads/updates
echo "Выпущена версия $version"

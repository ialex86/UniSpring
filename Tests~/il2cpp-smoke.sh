#!/usr/bin/env bash
# Build a high-stripping macOS IL2CPP player and run the write and cold-restart E2E phases.
#
# Usage:
#   Tests~/il2cpp-smoke.sh [/path/to/Unity]
#
# UNITY_PATH may be set instead of the argument; UNISPRING_SMOKE_HOST chooses the project folder.

set -euo pipefail

PACKAGE_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
UNITY="${1:-${UNITY_PATH:-/Applications/Unity/Hub/Editor/6000.6.6f1/Unity.app/Contents/MacOS/Unity}}"
if [[ ! -x "$UNITY" ]]; then
    echo "Unity executable not found: $UNITY" >&2
    exit 2
fi

HOST="${UNISPRING_SMOKE_HOST:-$PACKAGE_ROOT/.ci/Il2CppSmoke}"
rm -rf "$HOST"
mkdir -p "$(dirname "$HOST")"
cp -R "$PACKAGE_ROOT/Tests~/UnityProject" "$HOST"
mkdir -p "$HOST/Assets/Shop"
cp -R "$PACKAGE_ROOT/Samples~/PersistentShop/Runtime" "$HOST/Assets/Shop/Runtime"
cp -R "$PACKAGE_ROOT/Samples~/PersistentShop/Resources" "$HOST/Assets/Shop/Resources"
cp -R "$PACKAGE_ROOT/Tests~/Il2CppSmoke/Assets/Smoke" "$HOST/Assets/Smoke"
# Only the disposable copy of the sample uses this project's isolated save root.
sed -i '' 's/Application.persistentDataPath/Environment.GetEnvironmentVariable("UNISPRING_TEST_ROOT")/' "$HOST/Assets/Shop/Runtime/ShopSetup.cs"
grep -q UNISPRING_TEST_ROOT "$HOST/Assets/Shop/Runtime/ShopSetup.cs" || exit 1
mkdir -p "$HOST/Assets/Resources"
echo 'root = Debug' > "$HOST/Assets/Resources/logging.properties.txt"
cat > "$HOST/Packages/manifest.json" <<JSON
{
    "dependencies": {
        "com.ialex86.unispring": "file:$PACKAGE_ROOT",
        "com.unity.modules.imgui": "1.0.0",
        "com.unity.modules.jsonserialize": "1.0.0"
    }
}
JSON

echo "== 1/3 prepare (IL2CPP settings, scene, generated proxies)"
"$UNITY" -batchmode -nographics -quit -projectPath "$HOST" -buildTarget OSXUniversal \
    -executeMethod UniSpringSmoke.Editor.SmokeBuild.Prepare -logFile "$HOST/prepare.log" \
    || { echo "prepare failed, see $HOST/prepare.log" >&2; exit 1; }
for folder in "$HOST/Assets" "$HOST/Assets/Shop/Runtime"; do
    [[ -s "$folder/UniSpring.Generated.cs" ]] \
        || { echo "no generated proxies in $folder, see $HOST/prepare.log" >&2; exit 1; }
done

echo "== 2/3 build the IL2CPP player"
UNISPRING_SMOKE_OUTPUT="$HOST/Build/UniSpringSmoke.app" \
"$UNITY" -batchmode -nographics -quit -projectPath "$HOST" -buildTarget OSXUniversal \
    -executeMethod UniSpringSmoke.Editor.SmokeBuild.Player -logFile "$HOST/build.log" \
    || { echo "build failed, see $HOST/build.log" >&2; exit 1; }

export UNISPRING_TEST_ROOT="$(cd "$HOST" && pwd)/Saves"
unset UNISPRING_LOG_CONFIG UNISPRING_PROFILES
run_player() {
    local phase="$1" log="$HOST/$1.log" code=0
    echo "== 3/3 run: $phase"
    "$HOST/Build/UniSpringSmoke.app/Contents/MacOS/UniSpringSmoke" \
        -batchmode -nographics -logFile "$log" "-$phase" > "$HOST/$phase.stdout" 2>&1 &
    local player=$!
    for _ in $(seq 1 120); do
        kill -0 "$player" 2>/dev/null || break
        if [[ -f "$log" ]] && grep -Eq 'Exception:|Assertion failed' "$log"; then break; fi
        sleep 1
    done
    if kill -0 "$player" 2>/dev/null; then
        echo "player exception or 120 s timeout, see $log" >&2
        kill -KILL "$player" || true
        wait "$player" || true
        exit 1
    fi
    wait "$player" || code=$?
    grep "SMOKE" "$log" || true
    if [[ $code -ne 0 ]] || ! grep -q "UNISPRING SMOKE PASSED $phase" "$log" || grep -Eq 'SMOKE FAIL|Exception:|Assertion failed' "$log"; then
        echo "IL2CPP E2E FAILED (exit $code), see $log" >&2
        exit 1
    fi
}
run_player run
# DocumentFiles encodes IDs as UTF-8 hex: "a" has no backup, "b" has one.
for id in 61 62; do
    file="$UNISPRING_TEST_ROOT/UniSpringShopTutorial/Wallet/$id.doc"
    [[ -s "$file" ]] || { echo "Missing recovery fixture $file" >&2; exit 1; }
    echo 'truncated' > "$file"
done
run_player reopen
echo "IL2CPP E2E passed"

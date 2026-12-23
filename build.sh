#!/usr/bin/env bash
# 构建脚本。用法：
#   ./build.sh                          # NuGet feed 构建，不需要本机安装游戏
#   ./build.sh <游戏目录>               # 改用本机 SPT 安装的程序集（feed 未跟进新版本时）
#   GAME_DIR=<游戏目录> ./build.sh      # 同样效果，环境变量
set -euo pipefail

cd "$(dirname "$0")/src"

if [[ $# -ge 1 ]]; then
    GAME_DIR_IN="$1"
else
    GAME_DIR_IN="${GAME_DIR:-}"
fi

if [[ -n "${GAME_DIR_IN}" ]]; then
    echo "==> 本地程序集模式: ${GAME_DIR_IN}"
    dotnet build -c Release -p:GameDir="${GAME_DIR_IN}"
else
    echo "==> NuGet feed 模式（无需游戏安装）"
    dotnet build -c Release
fi

echo
echo "==> 产物:"
ls -la bin/Release/

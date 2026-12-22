#!/usr/bin/env bash
# Copyright (C) 2026 DNT_OF
# SPDX-License-Identifier: Apache-2.0
# Original project: https://github.com/DNTOF/EchoExpress
# 下载 SCP:SL 专用服务器 public-beta，仅把 Managed 程序集用于编译插件。
# 游戏程序集不入库、不打进发布制品。
set -euo pipefail

ROOT="${SCPSL_INSTALL_DIR:-${RUNNER_TEMP:-/tmp}/scpsl-server}"
STEAMCMD_DIR="${STEAMCMD_DIR:-${RUNNER_TEMP:-/tmp}/steamcmd}"
BETA="${SCPSL_STEAM_BETA:-public-beta}"

if command -v sudo >/dev/null 2>&1; then
  sudo dpkg --add-architecture i386
  sudo apt-get update
  sudo DEBIAN_FRONTEND=noninteractive apt-get install -y \
    libc6:i386 \
    lib32gcc-s1 \
    libstdc++6:i386 \
    ca-certificates \
    curl
fi

mkdir -p "${STEAMCMD_DIR}" "${ROOT}"
if [ ! -x "${STEAMCMD_DIR}/steamcmd.sh" ]; then
  curl -fsSL https://steamcdn-a.akamaihd.net/client/installer/steamcmd_linux.tar.gz \
    | tar xz -C "${STEAMCMD_DIR}"
fi

MANAGED="${ROOT}/SCPSL_Data/Managed"
attempt=1
max_attempts=4
while [ "${attempt}" -le "${max_attempts}" ]; do
  echo "SteamCMD 下载专用服务器：第 ${attempt}/${max_attempts} 次"
  if "${STEAMCMD_DIR}/steamcmd.sh" \
    +force_install_dir "${ROOT}" \
    +login anonymous \
    +app_update 996560 -beta "${BETA}" validate \
    +quit; then
    :
  else
    echo "SteamCMD 退出码非零，准备检查 Managed 程序集或重试。" >&2
  fi

  if [ -f "${MANAGED}/Assembly-CSharp.dll" ] && [ -f "${MANAGED}/LabApi.dll" ] && [ -f "${MANAGED}/Northwood.SCPSL.dll" ]; then
    break
  fi

  if [ "${attempt}" -eq "${max_attempts}" ]; then
    echo "专用服务器 Managed 目录缺少编译所需程序集：${MANAGED}" >&2
    exit 1
  fi

  sleep $((attempt * 10))
  attempt=$((attempt + 1))
done

if [ ! -f "${MANAGED}/Assembly-CSharp.dll" ] || [ ! -f "${MANAGED}/LabApi.dll" ]; then
  echo "专用服务器 Managed 目录缺少 Assembly-CSharp.dll 或 LabApi.dll：${MANAGED}" >&2
  exit 1
fi
if [ ! -f "${MANAGED}/Northwood.SCPSL.dll" ]; then
  echo "当前 Managed 目录没有 Northwood.SCPSL.dll，不能按 SCP:SL 15.0 编译。" >&2
  exit 1
fi

if [ -f "${ROOT}/steamapps/appmanifest_996560.acf" ]; then
  echo "专用服务器 buildid=$(awk -F'\"' '/"buildid"/ {print $4; exit}' "${ROOT}/steamapps/appmanifest_996560.acf")"
fi
export SCPSL_DIR="${MANAGED}"
echo "SCPSL_DIR=${MANAGED}"
if [ -n "${GITHUB_ENV:-}" ]; then
  echo "SCPSL_DIR=${MANAGED}" >> "${GITHUB_ENV}"
fi

#!/usr/bin/env bash
# Signs Windows programs and libraries (Authenticode) with Azure Artifact Signing – on Linux, with jsign.
# Called by vpk for every file of the package, Update.exe and Setup.exe (release.yml: --signTemplate), or by hand:
#   scripts/sign-windows.sh <file> …
# Files that carry a signature already (.NET, WebView2 …) keep the one of their maker.
#
# Environment: JSIGN_JAR (the jsign jar), SIGNING_ENDPOINT (e.g. weu.codesigning.azure.net), SIGNING_ACCOUNT,
# SIGNING_PROFILE and SIGNING_TOKEN (az account get-access-token --resource https://codesigning.azure.net).
# To try it without Azure: SIGNING_KEYSTORE (a .p12 file) with SIGNING_TOKEN as its password.
set -euo pipefail

: "${JSIGN_JAR:?}" "${SIGNING_TOKEN:?}"
export SIGNING_TOKEN
if [[ -n "${SIGNING_KEYSTORE:-}" ]]; then
  store=(--storetype PKCS12 --keystore "$SIGNING_KEYSTORE")
else
  : "${SIGNING_ENDPOINT:?}" "${SIGNING_ACCOUNT:?}" "${SIGNING_PROFILE:?}"
  endpoint="${SIGNING_ENDPOINT#https://}"
  store=(--storetype TRUSTEDSIGNING --keystore "${endpoint%/}" --alias "$SIGNING_ACCOUNT/$SIGNING_PROFILE")
fi

# Whether the file has an Authenticode signature: the PE header's certificate table is not empty.
signed() {
  python3 -I - "$1" <<'PY'
import struct, sys
with open(sys.argv[1], "rb") as f:
    head = f.read(4096)
pe = struct.unpack_from("<I", head, 0x3C)[0]
if head[:2] != b"MZ" or head[pe:pe + 4] != b"PE\0\0":
    sys.exit(f"{sys.argv[1]}: not a Windows program")
optional = pe + 24
directories = optional + (112 if struct.unpack_from("<H", head, optional)[0] == 0x20B else 96)
sys.exit(0 if struct.unpack_from("<I", head, directories + 4 * 8 + 4)[0] else 3)
PY
}

files=()
for file in "$@"; do
  state=0
  signed "$file" || state=$?
  case $state in
    0) echo "Already signed: $file" ;;
    3) files+=("$file") ;;
    *) exit 1 ;;
  esac
done
[[ ${#files[@]} -eq 0 ]] && exit 0

# The time stamp keeps the signature valid after the certificate, which Azure renews every few days.
java -jar "$JSIGN_JAR" "${store[@]}" --storepass env:SIGNING_TOKEN --alg SHA-256 \
  --tsaurl http://timestamp.acs.microsoft.com --tsmode RFC3161 --tsretries 5 --tsretrywait 10 \
  --name Neruna --url https://neruna.org "${files[@]}"

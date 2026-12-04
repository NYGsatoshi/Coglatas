#!/usr/bin/env bash
set -Eeuo pipefail

artifact_root="${1:?artifact directory is required}"
expected_sha="${2:?expected source SHA is required}"
repo_root="${3:-$PWD}"

source_sha_file="$artifact_root/source-sha"
image_name_file="$artifact_root/runtime-image-name"
image_id_file="$artifact_root/runtime-image-id"
image_archive="$artifact_root/runtime-image.tar.gz"

# Public PR Functional consumers download the existing, same-run .NET producer
# separately; Main's existing combined artifact remains byte-for-byte compatible.
dotnet_source_root="${4:-}"
if [[ -n "$dotnet_source_root" ]]; then
  if [[ "${GITHUB_EVENT_NAME:-}" != "pull_request" ]]; then
    echo "Separate .NET producer is supported only for the PR Functional artifact." >&2
    exit 1
  fi
  if [[ -e "$artifact_root/dotnet-release-build.tar" || -L "$artifact_root/dotnet-release-build.tar" ]]; then
    echo "PR Functional runtime must not duplicate the .NET producer archive." >&2
    exit 1
  fi
  producer_stamp="$dotnet_source_root/source-sha"
  if [[ ! -f "$producer_stamp" || -L "$producer_stamp" || ! -s "$producer_stamp" ]]; then
    echo "Separate .NET producer source stamp is missing or invalid." >&2
    exit 1
  fi
  if [[ "$(tr -d '\r\n' < "$producer_stamp")" != "$expected_sha" ]]; then
    echo "Separate .NET producer source differs from the checked-out revision." >&2
    exit 1
  fi
  dotnet_archive="$dotnet_source_root/dotnet-release-build.tar"
  if [[ -L "$dotnet_archive" ]]; then
    echo "Separate .NET producer archive must not be a symbolic link." >&2
    exit 1
  fi
else
  dotnet_archive="$artifact_root/dotnet-release-build.tar"
fi

for required in "$source_sha_file" "$image_name_file" "$image_id_file" "$image_archive" "$dotnet_archive"; do
  [[ -f "$required" ]] || {
    echo "Main build artifact is missing: $required" >&2
    exit 1
  }
done

source_sha="$(tr -d '\r\n' < "$source_sha_file")"
if [[ "$source_sha" != "$expected_sha" ]]; then
  echo "Main build artifact SHA $source_sha does not match expected revision $expected_sha." >&2
  exit 1
fi

tar -xf "$dotnet_archive" -C "$repo_root"

dotnet_sha_file="$repo_root/artifacts/ci/dotnet-build-sha"
[[ -f "$dotnet_sha_file" ]] || {
  echo "Redistributed .NET artifact is missing its SHA stamp." >&2
  exit 1
}
dotnet_sha="$(tr -d '\r\n' < "$dotnet_sha_file")"
if [[ "$dotnet_sha" != "$expected_sha" ]]; then
  echo "Redistributed .NET artifact SHA $dotnet_sha does not match expected revision $expected_sha." >&2
  exit 1
fi

image_name="$(tr -d '\r\n' < "$image_name_file")"
image_id="$(tr -d '\r\n' < "$image_id_file")"
expected_image_name="coglatas-main-runtime:$expected_sha"
if [[ "${GITHUB_EVENT_NAME:-}" == pull_request || "${GITHUB_EVENT_NAME:-}" == merge_group ]]; then
  expected_image_name="coglatas-pr-functional:$expected_sha"
fi
[[ "$image_name" == "$expected_image_name" ]] || {
  echo "Main runtime image name does not match the expected revision." >&2
  exit 1
}
[[ "$image_id" =~ ^sha256:[0-9a-f]{64}$ ]] || {
  echo "Main runtime image identity is invalid." >&2
  exit 1
}
gzip -dc "$image_archive" | docker load >/dev/null
actual_image_id="$(docker image inspect --format '{{.Id}}' "$image_name")"
binding_file=""
image_archive="$(realpath "$image_archive")"
if [[ "$actual_image_id" != "$image_id" ]]; then
  binding_file="$(realpath "$repo_root")/artifacts/ci/runtime-image-binding.json"
  python3 "$(dirname "${BASH_SOURCE[0]}")/runtime_image_identity.py" restore \
    --archive "$image_archive" --source-sha "$expected_sha" --image-name "$image_name" \
    --producer-id "$image_id" --engine-id "$actual_image_id" --binding "$binding_file" \
    --dotnet-stamp "$(realpath "$dotnet_sha_file")" || {
    echo "Loaded Main runtime image does not match its producer identity." >&2
    exit 1
  }
fi

if [[ -n "${GITHUB_ENV:-}" ]]; then
  {
    printf 'COGLATAS_APP_IMAGE=%s\n' "$image_name"
    printf 'COGLATAS_REUSE_PREBUILT_APP_IMAGE=1\n'
    printf 'COGLATAS_REUSE_PREBUILT_APP_IMAGE_ID=%s\n' "$image_id"
    printf 'COGLATAS_REUSE_PREBUILT_APP_ENGINE_ID=%s\n' "$actual_image_id"
    printf 'COGLATAS_REUSE_PREBUILT_APP_IMAGE_BINDING=%s\n' "$binding_file"
    printf 'COGLATAS_REUSE_PREBUILT_APP_IMAGE_ARCHIVE=%s\n' "$image_archive"
    printf 'COGLATAS_REUSE_PREBUILT_APP_SOURCE_SHA=%s\n' "$expected_sha"
    printf 'COGLATAS_REUSE_PREBUILT_DOTNET_STAMP=%s\n' "$(realpath "$dotnet_sha_file")"
    printf 'COGLATAS_REUSE_PREBUILT_DOTNET_BUILD=true\n'
  } >> "$GITHUB_ENV"
else
  printf 'Loaded main runtime image: %s\n' "$image_name"
fi

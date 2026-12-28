#!/usr/bin/env bash
set -euo pipefail

case "$EVAL_ARGS" in
  *workflows/live/azsdk-customized-code-update-tool/*) ;;
  *)
    echo "No TypeSpec customization fixtures in this shard."
    exit 0
    ;;
esac

version_file="$EVAL_SOURCES_DIRECTORY/artifacts/mcp/cli/copilot-cli-version.txt"
version=""
if [[ -e "$version_file" ]]; then
  version=$(<"$version_file")
fi
if [[ -z "$version" ]]; then
  echo "##vso[task.logissue type=warning]CopilotCliVersion is missing; installing the latest Copilot CLI."
  version=latest
elif [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+([-.][0-9A-Za-z.-]+)?$ ]]; then
  echo "Invalid CopilotCliVersion in $version_file: '$version'" >&2
  version=latest
fi

npmrc="$EVAL_SOURCES_DIRECTORY/.npmrc"
node_modules="$EVAL_SOURCES_DIRECTORY/evals/fixtures/typespec-dependencies/node_modules"
copilot_dir="$EVAL_AGENT_TEMP_DIRECTORY/azsdk-copilot"
platform=$(node -p '`${process.platform}-${process.arch}`')
mkdir -p "$copilot_dir"

npm ci --userconfig "$npmrc"
archive=$(npm pack --userconfig "$npmrc" --ignore-scripts --pack-destination "$copilot_dir" "@github/copilot-$platform@$version")
tar -xzf "$copilot_dir/$archive" -C "$copilot_dir" --strip-components=1 package/copilot
chmod +x "$copilot_dir/copilot"
"$copilot_dir/copilot" --version

echo "##vso[task.setvariable variable=AZSDK_EVAL_NPM_USERCONFIG]$npmrc"
echo "##vso[task.setvariable variable=AZSDK_EVAL_NODE_MODULES]$node_modules"
echo "##vso[task.setvariable variable=AZSDK_COPILOT_CLI_PATH]$copilot_dir/copilot"
echo "##vso[task.prependpath]$node_modules/.bin"
echo "##vso[task.prependpath]$copilot_dir"

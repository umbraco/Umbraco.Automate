#!/bin/bash
# Shared check for --skip-template-install.
#
# Source it (don't execute it) before removing or creating a site, with VERSION_MAJOR set:
#     . "$SCRIPT_DIR/require-template.sh"
#
# Umbraco.Templates is installed once for the whole machine and shared by every version line and
# worktree, so the installed version can be another major than this branch needs.

INSTALLED_TEMPLATE_VERSION=$(DOTNET_CLI_UI_LANGUAGE=en dotnet new uninstall 2>/dev/null | tr -d '\r' \
    | awk '$1 == "Umbraco.Templates" && NF == 1 { found = 1; next } found && $1 == "Version:" { print $2; exit }')
if [ "${INSTALLED_TEMPLATE_VERSION%%.*}" != "$VERSION_MAJOR" ]; then
    echo "ERROR: This branch needs Umbraco.Templates v$VERSION_MAJOR, but the installed version is: ${INSTALLED_TEMPLATE_VERSION:-none}." >&2
    echo "Run this again without --skip-template-install to install the right one." >&2
    exit 1
fi

#!/bin/bash
# Unified Demo Site Setup Script
# Creates a shared demo site with Umbraco.Automate

set -e

# Determine repository root (parent of scripts folder)
SCRIPT_DIR="$( cd "$( dirname "${BASH_SOURCE[0]}" )" &>/dev/null && pwd )"
REPO_ROOT="$( cd "$SCRIPT_DIR/.." &>/dev/null && pwd )"

# Change to repository root to ensure consistent behavior
cd "$REPO_ROOT" || exit 1

# Parse arguments
SKIP_TEMPLATE_INSTALL=false
FORCE=false
SKIP_SOLUTION=false
NO_RESTORE=false
SKIP_DEV_PORT=false

while [[ $# -gt 0 ]]; do
    case $1 in
        --skip-template-install|-s)
            SKIP_TEMPLATE_INSTALL=true
            shift
            ;;
        --skip-solution)
            SKIP_SOLUTION=true
            shift
            ;;
        --no-restore)
            NO_RESTORE=true
            shift
            ;;
        --skip-dev-port)
            SKIP_DEV_PORT=true
            shift
            ;;
        --force|-f)
            FORCE=true
            shift
            ;;
        --help|-h)
            echo "Usage: $0 [OPTIONS]"
            echo ""
            echo "Options:"
            echo "  -s, --skip-template-install  Skip reinstalling Umbraco.Templates"
            echo "  -f, --force                  Recreate demo if it already exists"
            echo "      --skip-solution          Don't create Umbraco.Automate.local.slnx (CI builds the demo project directly)"
            echo "      --no-restore             Don't restore while scaffolding (CI builds the site next, which restores)"
            echo "      --skip-dev-port          Leave out Umbraco.Community.WorktreeDevPort (CI sets ASPNETCORE_URLS itself)"
            echo "  -h, --help                   Show this help message"
            exit 0
            ;;
        *)
            echo "Unknown option: $1"
            echo "Use --help for usage information"
            exit 1
            ;;
    esac
done

echo "========================================="
echo "Umbraco.Automate Demo Site Setup"
echo "========================================="
echo "Working directory: $REPO_ROOT"
echo ""

# Toolchain check (shared with build-frontend.sh). Sourced so a PATH fix sticks.
REQUIRE_NODE_REPO_ROOT="$REPO_ROOT" . "$SCRIPT_DIR/require-node.sh"
echo ""

# Detect template version and major from Directory.Packages.props.
# The Umbraco.Cms.Core version (lower bound if a range, or the fixed version) is the right
# template version to scaffold the demo site against.
PACKAGES_PROPS_PATH="$REPO_ROOT/Directory.Packages.props"
if [ ! -f "$PACKAGES_PROPS_PATH" ]; then
    echo "ERROR: Could not find $PACKAGES_PROPS_PATH" >&2
    exit 1
fi
# Try range format first: Version="[18.0.0,...)"
TEMPLATE_VERSION=$(grep -oE 'Include="Umbraco\.Cms\.Core" Version="\[[^],]+' "$PACKAGES_PROPS_PATH" | grep -oE '\[[^],]+' | tr -d '[')
if [ -z "$TEMPLATE_VERSION" ]; then
    # Try fixed version format: Version="18.0.0"
    TEMPLATE_VERSION=$(grep -oE 'Include="Umbraco\.Cms\.Core" Version="[^"\[]*"' "$PACKAGES_PROPS_PATH" | grep -oE '"[^"\[]*"$' | tr -d '"')
fi
if [ -z "$TEMPLATE_VERSION" ]; then
    echo "ERROR: Could not find Umbraco.Cms.Core version in $PACKAGES_PROPS_PATH" >&2
    exit 1
fi
VERSION_MAJOR=$(echo "$TEMPLATE_VERSION" | cut -d. -f1)
IS_TEMPLATE_PRERELEASE=false
if echo "$TEMPLATE_VERSION" | grep -q '-'; then
    IS_TEMPLATE_PRERELEASE=true
fi
echo "Target Umbraco.Cms template version: $TEMPLATE_VERSION (v$VERSION_MAJOR)"
echo ""

# Versioned demo directory: demos/vN/
DEMO_DIR="demos/v${VERSION_MAJOR}"
DEMO_SITE_DIR="${DEMO_DIR}/Umbraco.Automate.DemoSite"

# Check if demo already exists
if [ -d "$DEMO_DIR" ] && [ "$FORCE" = false ]; then
    echo "Demo folder '$DEMO_DIR' already exists. Use --force to recreate."
    echo "Or open the existing Umbraco.Automate.local.slnx"
    exit 0
fi

if [ "$SKIP_TEMPLATE_INSTALL" = true ]; then
    . "$SCRIPT_DIR/require-template.sh"
fi

# Clean up existing demo if Force
if [ "$FORCE" = true ] && [ -d "$DEMO_DIR" ]; then
    echo "Removing existing demo folder '$DEMO_DIR'..."
    rm -rf "$DEMO_DIR"
fi

if [ "$FORCE" = true ] && [ -f "Umbraco.Automate.local.slnx" ]; then
    rm -f "Umbraco.Automate.local.slnx"
fi

# Step 1: Install Umbraco templates
if [ "$SKIP_TEMPLATE_INSTALL" = false ]; then
    echo "Installing Umbraco templates ($TEMPLATE_VERSION)..."
    # Uninstall any existing version to avoid conflicts
    echo "Removing any existing Umbraco.Templates installations..."
    if dotnet new uninstall 2>&1 | grep -q "Umbraco\.Templates"; then
        dotnet new uninstall Umbraco.Templates 2>/dev/null || true
    fi
    if [ "$IS_TEMPLATE_PRERELEASE" = true ]; then
        # Prerelease templates require the umbracoprereleases MyGet feed to be configured.
        # If not yet configured: dotnet nuget add source https://www.myget.org/F/umbracoprereleases/api/v3/index.json --name UmbracoPreReleases
        echo "NOTE: Prerelease template ($TEMPLATE_VERSION) requires the umbracoprereleases MyGet source."
    fi
    dotnet new install "Umbraco.Templates::${TEMPLATE_VERSION}" --force
fi

# Step 2: Create demo folder with build overrides
echo "Creating demo folder '$DEMO_DIR'..."
mkdir -p "$DEMO_DIR"

# Disable package validation for demo folder
cp "$SCRIPT_DIR/templates/Directory.Build.props" "$DEMO_DIR/Directory.Build.props"

# Disable central package management for demo folder
cp "$SCRIPT_DIR/templates/Directory.Packages.props" "$DEMO_DIR/Directory.Packages.props"

# Step 3: Create the Umbraco demo site
echo "Creating Umbraco demo site..."
pushd "$DEMO_DIR" > /dev/null
# --no-restore (CI only): `dotnet new` and each `dotnet add package` otherwise restore the whole
# site, and the caller builds the site straight afterwards, which restores it once against the
# final package list. It also skips the template update check.
NEW_ARGS=()
ADD_PACKAGE_ARGS=()
if [ "$NO_RESTORE" = true ]; then
    NEW_ARGS=(--no-restore --no-update-check)
    ADD_PACKAGE_ARGS=(--no-restore)
fi
dotnet new umbraco --force -n "Umbraco.Automate.DemoSite" --friendly-name "Administrator" --email "admin@example.com" --password "password1234" --development-database-type SQLite "${NEW_ARGS[@]}"
popd > /dev/null

# Step 3.1: Install Clean starter kit
# Clean's major version matched the CMS major only from v19 — map explicitly and add
# new entries as majors are released. Floating patterns keep multi-version installs correct:
#   17 -> 7.*    (stable)
#   18 -> 8.*-*  (the CMS-v18-compatible Clean, e.g. 8.0.0-rc1, is still prerelease)
#   19 -> 19.*-* (Clean 19 follows the CMS major; still prerelease, e.g. 19.0.0-beta01)
case "$VERSION_MAJOR" in
    17) CLEAN_VERSION="7.*" ;;
    18) CLEAN_VERSION="8.*-*" ;;
    19) CLEAN_VERSION="19.*-*" ;;
    *)  CLEAN_VERSION="" ;;
esac
pushd "$DEMO_SITE_DIR" > /dev/null
if [ -n "$CLEAN_VERSION" ]; then
    echo "Installing Clean starter kit..."
    dotnet add package Clean --version "$CLEAN_VERSION" "${ADD_PACKAGE_ARGS[@]}"
else
    echo "Warning: No Clean version mapping for v$VERSION_MAJOR, using latest stable."
    dotnet add package Clean "${ADD_PACKAGE_ARGS[@]}"
fi
popd > /dev/null

# Step 3.2: Install the launch profile (the dev port itself is assigned in step 3.3)
echo "Installing launch profile..."
mkdir -p "$DEMO_SITE_DIR/Properties"
cp "$SCRIPT_DIR/templates/launchSettings.json" "$DEMO_SITE_DIR/Properties/launchSettings.json"

# Step 3.3: Add Umbraco.Community.WorktreeDevPort for a stable per-worktree dev port
# Pinned: an unpinned add froze whatever was latest. 0.4.0+ saves the port in a wdp-port file
# (read with `git wdp-port`) and skips ports other worktrees have saved; 0.4.1 stops
# worktrees that start together sharing a port.
WORKTREE_DEV_PORT_VERSION="0.4.1"
# --skip-dev-port (CI only): it only picks a port when ASPNETCORE_URLS is unset, and CI sets the
# URL and runs with --no-launch-profile.
if [ "$SKIP_DEV_PORT" = false ]; then
    echo "Adding Umbraco.Community.WorktreeDevPort for a stable per-worktree dev port..."
    pushd "$DEMO_SITE_DIR" > /dev/null
    dotnet add package Umbraco.Community.WorktreeDevPort --version "$WORKTREE_DEV_PORT_VERSION" "${ADD_PACKAGE_ARGS[@]}"
    popd > /dev/null
else
    echo "Skipping Umbraco.Community.WorktreeDevPort (--skip-dev-port)"
fi

# Step 3.4: Point Umbraco.Automate at the CMS database, and keep 44380 for the main checkout
# Automate needs its own connection string (defaults to umbracoAutomateDbDSN) or it throws
# on first run. For the demo we reuse the CMS SQLite connection (umbracoDbDSN) via
# UseNamedConnectionString so a single database backs both CMS and Automate. This must be
# configured before the first run, otherwise startup fails. Node is guaranteed present by the
# toolchain check above, so we use it to edit the JSON robustly (no jq dependency).
# WorktreeDevPort:MainWorktreePort keeps the familiar 44380 for the main checkout; linked
# worktrees get their own port from the 44300+ pool and never take 44380.
echo "Configuring Umbraco.Automate to share the CMS database..."
DEV_SETTINGS_PATH="$DEMO_SITE_DIR/appsettings.Development.json"
node -e '
const fs = require("fs");
const p = process.argv[1];
const s = JSON.parse(fs.readFileSync(p, "utf8"));
s.Umbraco = s.Umbraco || {};
s.Umbraco.Automate = s.Umbraco.Automate || {};
s.Umbraco.Automate.UseNamedConnectionString = "umbracoDbDSN";
if (process.argv[2] !== "true") {
  s.WorktreeDevPort = s.WorktreeDevPort || {};
  s.WorktreeDevPort.MainWorktreePort = 44380;
}
fs.writeFileSync(p, JSON.stringify(s, null, 2) + "\n");
' "$DEV_SETTINGS_PATH" "$SKIP_DEV_PORT"

# Helper function to add all projects from a product's src and tests folders
add_product_projects() {
    local product_folder="$1"
    local solution_folder="$2"

    local count=0
    for sub in src tests; do
        local sub_path="$product_folder/$sub"
        if [ -d "$sub_path" ]; then
            while IFS= read -r -d '' proj; do
                local proj_name=$(basename "$proj")
                echo "  Adding $proj_name"
                dotnet sln "Umbraco.Automate.local.slnx" add "$proj" --solution-folder "$solution_folder" 2>/dev/null || true
                count=$((count + 1))
            done < <(find "$sub_path" -name "*.csproj" -print0)
        fi
    done
    echo "  Added $count projects"
}

if [ "$SKIP_SOLUTION" = false ]; then
    # Step 4: Create unified solution
    echo "Creating unified solution..."
    dotnet new sln -n "Umbraco.Automate.local" --force

    # Step 5: Add Core projects
    echo "Adding Umbraco.Automate projects..."
    add_product_projects "Umbraco.Automate" "Core"

    # Step 6: Add OpenIddict projects
    echo "Adding Umbraco.Automate.OpenIddict projects..."
    add_product_projects "Umbraco.Automate.OpenIddict" "OpenIddict"

    # Step 7: Add Slack projects
    echo "Adding Umbraco.Automate.Slack projects..."
    add_product_projects "Umbraco.Automate.Slack" "Slack"

    # Step 8: Add demo site to solution
    echo "Adding demo site to solution..."
    dotnet sln "Umbraco.Automate.local.slnx" add "$DEMO_SITE_DIR/Umbraco.Automate.DemoSite.csproj" --solution-folder "Demo"
else
    echo "Skipping the local solution (--skip-solution)"
fi

# Step 7: Add project references to demo site
echo "Adding project references to demo site..."
DEMO_PROJECT="$DEMO_SITE_DIR/Umbraco.Automate.DemoSite.csproj"

# Core references (Startup + Web.StaticAssets)
REFERENCES=(
    "Umbraco.Automate/src/Umbraco.Automate.Startup/Umbraco.Automate.Startup.csproj"
    "Umbraco.Automate/src/Umbraco.Automate.Web.StaticAssets/Umbraco.Automate.Web.StaticAssets.csproj"
)

# OpenIddict add-on
if [ -f "Umbraco.Automate.OpenIddict/src/Umbraco.Automate.OpenIddict/Umbraco.Automate.OpenIddict.csproj" ]; then
    REFERENCES+=("Umbraco.Automate.OpenIddict/src/Umbraco.Automate.OpenIddict/Umbraco.Automate.OpenIddict.csproj")
fi

# Slack add-on
if [ -f "Umbraco.Automate.Slack/src/Umbraco.Automate.Slack/Umbraco.Automate.Slack.csproj" ]; then
    REFERENCES+=("Umbraco.Automate.Slack/src/Umbraco.Automate.Slack/Umbraco.Automate.Slack.csproj")
fi

# One call for all of them: each `dotnet add reference` costs about a second
dotnet add "$DEMO_PROJECT" reference "${REFERENCES[@]}"

echo ""
echo "========================================="
echo "Setup Complete!"
echo "========================================="
echo ""
echo "Solution: Umbraco.Automate.local.slnx"
echo "Demo site: $DEMO_SITE_DIR"
echo ""
echo "Credentials:"
echo "  Email: admin@example.com"
echo "  Password: password1234"
echo ""
echo "Next steps:"
echo "  1. Open Umbraco.Automate.local.slnx in your IDE"
echo "  2. Build the solution"
echo "  3. Run the Umbraco.Automate.DemoSite project"
echo ""

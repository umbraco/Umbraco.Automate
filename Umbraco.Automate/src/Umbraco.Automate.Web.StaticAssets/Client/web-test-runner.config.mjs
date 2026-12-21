import { mkdirSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";
import { join, relative, sep } from "node:path";
import { build } from "esbuild";
import { defaultReporter } from "@web/test-runner";
import { esbuildPlugin } from "@web/dev-server-esbuild";
import { playwrightLauncher } from "@web/test-runner-playwright";
import { junitReporter } from "@web/test-runner-junit-reporter";

/**
 * React and react-dom ship only as CommonJS, which the browser can't import. Bundle them once,
 * before the run, into ES modules that keep their named exports, and point every import of
 * them there. One bundle with shared chunks, so the canvas and React Flow get one React.
 */
const reactPackages = [
    "react",
    "react/jsx-runtime",
    "react/jsx-dev-runtime",
    "react-dom",
    "react-dom/client",
    // CommonJS dependencies of React Flow's store (zustand).
    "use-sync-external-store/shim",
    "use-sync-external-store/shim/with-selector",
    "use-sync-external-store/shim/with-selector.js",
];
const cacheDir = join("node_modules", ".cache", "wtr-react");

async function bundleReact() {
    const require = createRequire(import.meta.url);
    const entryDir = join(cacheDir, "entries");
    mkdirSync(entryDir, { recursive: true });
    const entryPoints = reactPackages.map((pkg) => {
        const names = Object.keys(require(pkg)).filter((n) => n !== "default" && /^[A-Za-z_$][\w$]*$/.test(n));
        const file = join(entryDir, pkg.replace(/\//g, "__") + ".js");
        writeFileSync(file, `import M from '${pkg}';\nexport default M;\nexport const { ${names.join(", ")} } = M;\n`);
        return file;
    });
    await build({
        entryPoints,
        bundle: true,
        splitting: true,
        format: "esm",
        outdir: cacheDir,
        define: { "process.env.NODE_ENV": '"development"' },
        logLevel: "warning",
    });
}

function reactEsm() {
    return {
        name: "react-esm",
        async serverStart() {
            await bundleReact();
        },
        resolveImport({ source }) {
            if (reactPackages.includes(source)) {
                return `/${cacheDir.replace(/\\/g, "/")}/${source.replace(/\//g, "__")}.js`;
            }
        },
    };
}

/**
 * The URL of a file that npm workspaces hoisted above rootDir. Web Dev Server serves files
 * outside the root as `/__wds-outside-root__/<levels up>/<path from there>`.
 */
function outsideRootUrl(specifier) {
    const file = createRequire(import.meta.url).resolve(specifier);
    const parts = relative(process.cwd(), file).split(sep);
    const levelsUp = parts.filter((p) => p === "..").length;
    return `/__wds-outside-root__/${levelsUp}/${parts.filter((p) => p !== "..").join("/")}`;
}

/** @type {import('@web/test-runner').TestRunnerConfig} */
export default {
    rootDir: ".",
    files: ["./src/**/*.test.ts", "./src/**/*.test.tsx", "!**/node_modules/**"],
    nodeResolve: {
        exportConditions: ["development", "browser", "import"],
        preferBuiltins: false,
        browser: true,
    },
    browsers: [playwrightLauncher({ product: "chromium" })],
    reporters: [defaultReporter(), junitReporter({ outputPath: "./TESTS-junit.xml" })],
    plugins: [reactEsm(), esbuildPlugin({ ts: true, tsx: true, tsconfig: "./tsconfig.json", target: "auto" })],
    filterBrowserLogs: ({ args }) => !args.some((a) => typeof a === "string" && a.includes("Lit is in dev mode")),
    testRunnerHtml: (testFramework) =>
        `<html lang="en-us">
            <head>
                <meta charset="UTF-8" />
                <link rel="stylesheet" href="${outsideRootUrl("@xyflow/react/dist/style.css")}" />
                <link rel="stylesheet" href="/src/automation/workspace/automation/canvas/canvas.styles.css" />
                <script>window.process = { env: { NODE_ENV: "development" } };</script>
                <script type="module">
                    await import("${testFramework}");
                </script>
            </head>
            <body></body>
        </html>`,
};

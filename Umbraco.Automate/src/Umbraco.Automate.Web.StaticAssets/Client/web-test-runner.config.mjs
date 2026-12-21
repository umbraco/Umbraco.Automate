import { defaultReporter } from "@web/test-runner";
import { esbuildPlugin } from "@web/dev-server-esbuild";
import { playwrightLauncher } from "@web/test-runner-playwright";
import { junitReporter } from "@web/test-runner-junit-reporter";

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
    plugins: [esbuildPlugin({ ts: true, tsx: true, tsconfig: "./tsconfig.json", target: "auto" })],
    filterBrowserLogs: ({ args }) => !args.some((a) => typeof a === "string" && a.includes("Lit is in dev mode")),
};

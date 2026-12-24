import { defineConfig } from "rolldown";

// Bundle tsp-client and all of its dependencies into a single file so the published
// package has no runtime dependencies for consumers to install or lock.
export default defineConfig({
  input: "src/index.ts",
  platform: "node",
  transform: {
    // Bundled CommonJS dependencies (e.g. yargs) reference these, which don't exist in ESM.
    define: {
      __dirname: "import.meta.dirname",
      __filename: "import.meta.filename",
    },
  },
  output: {
    dir: "dist",
    entryFileNames: "index.js",
    format: "esm",
    sourcemap: true,
  },
});

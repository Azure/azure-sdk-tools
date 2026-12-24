import { execSync } from "node:child_process";
import pkg from "../../package.json" with { type: "json" };

execSync(`npm install --global ${pkg.packageManager}`, { stdio: "inherit" });

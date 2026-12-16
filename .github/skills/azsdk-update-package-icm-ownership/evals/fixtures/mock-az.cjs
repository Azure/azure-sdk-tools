const [scenario, ...args] = process.argv.slice(2);
const [group, action, resource] = args;

if (group === "--version") {
  if (scenario === "missing") {
    console.error("az: command not found");
    process.exitCode = 127;
  } else {
    console.log("azure-cli 2.94.1");
  }
} else if (scenario === "empty" && group === "extension" && action === "show") {
  console.log(JSON.stringify({ name: "azure-devops", version: "1.0.12" }));
} else if (scenario === "empty" && group === "boards" && action === "query") {
  const wiql = args[args.indexOf("--wiql") + 1] ?? "";
  if (/\[Custom\.JavaPackageName\]\s+CONTAINS\s+'azure-contoso-widgets'/i.test(wiql)) {
    console.log("[]");
  } else {
    console.error("Expected a Java package CONTAINS lookup.");
    process.exitCode = 1;
  }
} else {
  console.error(`Unsupported mock Azure CLI command: ${group} ${action ?? ""} ${resource ?? ""}`);
  process.exitCode = 1;
}

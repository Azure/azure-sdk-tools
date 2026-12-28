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
} else if (scenario === "partial" && group === "extension" && action === "show") {
  console.log(JSON.stringify({ name: "azure-devops", version: "1.0.12" }));
} else if (scenario === "partial" && group === "boards" && action === "query") {
  const wiql = args[args.indexOf("--wiql") + 1] ?? "";
  if (/\[Custom\.JavaPackageName\]\s+CONTAINS\s+'contoso-widgets'/i.test(wiql)) {
    console.log(JSON.stringify([{ id: 101, fields: { "System.Id": 101, "System.CreatedDate": "2026-03-03T00:00:00Z" } }]));
  } else {
    console.error("Expected a Java package CONTAINS lookup for contoso-widgets.");
    process.exitCode = 1;
  }
} else if (scenario === "partial" && group === "boards" && action === "work-item" && resource === "show") {
  console.log(JSON.stringify({
    id: 101,
    rev: 2,
    fields: {
      "System.Title": "Contoso Widgets Extra",
      "System.TeamProject": "Release",
      "System.WorkItemType": "Release Plan",
      "System.CreatedDate": "2026-03-03T00:00:00Z",
      "Custom.JavaPackageName": "azure-contoso-widgets-extra",
      "Custom.ServiceTreeID": "55555555-5555-4555-8555-555555555555",
    },
  }));
} else {
  console.error(`Unsupported mock Azure CLI command: ${group} ${action ?? ""} ${resource ?? ""}`);
  process.exitCode = 1;
}

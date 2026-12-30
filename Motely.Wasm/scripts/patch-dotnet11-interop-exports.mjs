// Patches Bootsharp 0.10's bundled dotnet.runtime.js to fall back to .NET 11's
// renamed `_SystemInteropJS_*` wasm exports (`CompleteTask`, `CallDelegate`,
// `ReleaseJSOwnedObjectByGCHandle`, `GetManagedStackTrace`, `BindAssemblyExports`).
//
// Why: .NET 11's System.Runtime.InteropServices.JavaScript exports those entrypoints
// as `_SystemInteropJS_<Name>`, while Bootsharp 0.10-alpha.3 ships a .NET 10
// dotnet.runtime.js that only looks up
// `_System_Runtime_InteropServices_JavaScript_JavaScriptExports_<Name>`.
// Without this fallback, any JS Promise resolving back into a C# Task (such as
// JamlFiles / Bootsharp.FileSystem calls) fails with:
//   Missing wasm export '_System_Runtime_InteropServices_JavaScript_JavaScriptExports_CompleteTask'
import { readFileSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, join } from "node:path";

const here = dirname(fileURLToPath(import.meta.url));
const runtimePath = join(here, "..", "bin", "motely-wasm", "dotnet", "dotnet.runtime.js");

const original = readFileSync(runtimePath, "utf8");
const MARKER = "_SystemInteropJS_";
if (original.includes(MARKER)) {
    console.log("patch-dotnet11-interop-exports: already applied, skipping");
    process.exit(0);
}

// Match the minified En(e) helper:
//   const t=<rt>.runtime_interop_namespace+"."+<rt>.runtime_interop_exports_classname+"."+e,
//         n=<fn>("_"+t),
//         r=<mod>[n];
const pattern =
    /(const\s+[A-Za-z_$][\w$]*=[A-Za-z_$][\w$]*\.runtime_interop_namespace\+"\."\+[A-Za-z_$][\w$]*\.runtime_interop_exports_classname\+"\."\+)([A-Za-z_$][\w$]*)(,[A-Za-z_$][\w$]*=[A-Za-z_$][\w$]*\("_"\+[A-Za-z_$][\w$]*\),)([A-Za-z_$][\w$]*=)([A-Za-z_$][\w$]*)(\[[A-Za-z_$][\w$]*\])/;

if (!pattern.test(original)) {
    throw new Error(
        "patch-dotnet11-interop-exports: could not locate JavaScriptExports lookup in dotnet.runtime.js"
    );
}

const patched = original.replace(
    pattern,
    (_m, pre, argName, mid, assign, modVar, lookup) =>
        `${pre}${argName}${mid}${assign}${modVar}${lookup}??${modVar}["_SystemInteropJS_"+${argName}]`
);

writeFileSync(runtimePath, patched, "utf8");
console.log("patch-dotnet11-interop-exports: patched _SystemInteropJS_* fallback into bin/motely-wasm/dotnet/dotnet.runtime.js");

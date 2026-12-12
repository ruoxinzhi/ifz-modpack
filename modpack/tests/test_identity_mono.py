"""Run the credential contract under the installed game's Unity Mono, without launching Unity.

Usage: python modpack/tests/test_identity_mono.py --game "D:\\SteamLibrary\\steamapps\\common\\Infection Free Zone"
Only isolated temporary credentials and build outputs are written. Game files are read-only.
"""
import argparse
import ctypes
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[2]
MOD = ROOT / "modpack"


def execute(game, assembly):
    managed = game / "Infection Free Zone_Data" / "Managed"
    runtime = game / "MonoBleedingEdge" / "EmbedRuntime" / "mono-2.0-bdwgc.dll"
    mono = ctypes.CDLL(str(runtime))

    def api(name, restype, *argtypes):
        function = getattr(mono, name)
        function.restype, function.argtypes = restype, argtypes
        return function

    api("mono_set_assemblies_path", None, ctypes.c_char_p)(os.fsencode(managed))
    api("mono_set_dirs", None, ctypes.c_char_p, ctypes.c_char_p)(
        os.fsencode(managed), os.fsencode(game / "MonoBleedingEdge" / "etc"))
    api("mono_config_parse", None, ctypes.c_char_p)(None)
    domain = api("mono_jit_init_version", ctypes.c_void_p, ctypes.c_char_p, ctypes.c_char_p)(
        b"ifz-identity-test", b"v4.0.30319")
    open_assembly = api("mono_domain_assembly_open", ctypes.c_void_p, ctypes.c_void_p, ctypes.c_char_p)
    if not domain or not open_assembly(domain, os.fsencode(managed / "Newtonsoft.Json.dll")):
        raise RuntimeError("Unity Mono or Newtonsoft.Json failed to load")
    loaded = open_assembly(domain, os.fsencode(assembly))
    if not loaded:
        raise RuntimeError("Credential test assembly failed to load")
    argv = (ctypes.c_char_p * 1)(os.fsencode(assembly))
    return api("mono_jit_exec", ctypes.c_int, ctypes.c_void_p, ctypes.c_void_p,
               ctypes.c_int, ctypes.POINTER(ctypes.c_char_p))(domain, loaded, 1, argv)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--game", type=Path, required=True)
    parser.add_argument("--execute", type=Path, help=argparse.SUPPRESS)
    args = parser.parse_args()
    game = args.game.resolve()
    if args.execute:
        return execute(game, args.execute.resolve())
    managed = game / "Infection Free Zone_Data" / "Managed"
    runtime = game / "MonoBleedingEdge" / "EmbedRuntime" / "mono-2.0-bdwgc.dll"
    for path in (runtime, managed / "mscorlib.dll", managed / "Newtonsoft.Json.dll"):
        if not path.is_file():
            parser.error("missing game runtime input: " + str(path))
    sdk = ROOT / "tools" / "dotnet-sdk"
    csc = next((sdk / "sdk").glob("*/Roslyn/bincore/csc.dll"))
    reference = MOD / "deps" / "ref472" / "build" / ".NETFramework" / "v4.7.2"
    output = MOD / "tests" / "bin" / "identity-mono"
    output.mkdir(parents=True, exist_ok=True)
    assembly = output / "IdentityRuntimeProbe.exe"
    sources = [MOD / "src" / "NetIdentity.cs", MOD / "src" / "NetProto.cs",
               MOD / "tests" / "IdentityCredentialRegressionTests.cs",
               MOD / "tests" / "fixtures" / "identity-runtime" / "Probe.cs"]
    command = [str(sdk / "dotnet.exe"), str(csc), "/noconfig", "/nostdlib+", "/target:exe",
               "/langversion:7.3", "/deterministic+", "/out:" + str(assembly)]
    command += ["/r:" + str(reference / name) for name in
                ("mscorlib.dll", "System.dll", "System.Core.dll", "Facades/netstandard.dll")]
    command += ["/r:" + str(managed / "Newtonsoft.Json.dll")] + [str(path) for path in sources]
    build = subprocess.run(command, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if build.returncode:
        print(build.stdout + build.stderr)
        return build.returncode
    fingerprints = {str(path): hashlib.sha256(path.read_bytes()).hexdigest()
                    for path in sources + [runtime, managed / "mscorlib.dll", managed / "Newtonsoft.Json.dll", assembly]}
    print(json.dumps({"inputs_sha256": fingerprints}, indent=2), flush=True)
    # Keep the embedded Mono runtime in a child process, away from the test driver.
    return subprocess.run([sys.executable, str(Path(__file__).resolve()), "--game", str(game),
                           "--execute", str(assembly)]).returncode


if __name__ == "__main__":
    sys.exit(main())

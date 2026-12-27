"""Run the release smoke tests on the locally installed Unity Mono runtime."""
import os
import sys
from ctypes import CDLL, CFUNCTYPE, POINTER, c_char_p, c_float, c_int, c_void_p
from pathlib import Path


def path(value):
    return str(value).encode("utf-8")


managed = Path(os.environ["CAPTAIN_INDUSTRY_MANAGED_PATH"]).resolve(strict=True)
runtime = managed.parent.parent / "MonoBleedingEdge"
bin_dir = runtime / "EmbedRuntime"
exe = Path(__file__).resolve().parent / "bin/Release/net48/LiveSmoke.exe"
flags = [path(arg) for arg in sys.argv[1:]]
os.chdir(exe.parent)
search = os.add_dll_directory(str(bin_dir))
mono = CDLL(str(bin_dir / "mono-2.0-bdwgc.dll"))


def api(name, result, *params):
    fn = getattr(mono, name)
    fn.restype = result
    fn.argtypes = params
    return fn


api("mono_set_dirs", None, c_char_p, c_char_p)(path(managed), path(runtime / "etc"))
api("mono_set_assemblies_path", None, c_char_p)(path(exe.parent) + b";" + path(managed))
api("mono_config_parse", None, c_char_p)(None)
init = api("mono_jit_init_version", c_void_p, c_char_p, c_char_p)
open_assembly = api("mono_domain_assembly_open", c_void_p, c_void_p, c_char_p)
execute = api("mono_jit_exec", c_int, c_void_p, c_void_p, c_int, POINTER(c_char_p))
cleanup = api("mono_jit_cleanup", None, c_void_p)
domain = init(b"LiveSmoke", b"v4.0.30319")
if not domain:
    raise SystemExit("Mono initialization failed")
try:
    # No Unity scene runs. Supply defaults for renderer static initialization.
    register = api("mono_add_internal_call", None, c_char_p, c_void_p)
    string_id = CFUNCTYPE(c_int, c_void_p)(lambda _: 1)
    register(b"UnityEngine.Shader::PropertyToID_Injected", string_id)
    register(b"UnityEngine.Animator::StringToHash_Injected", string_id)
    get_int = CFUNCTYPE(c_int, c_void_p, c_int)(lambda _key, default: default)
    register(b"UnityEngine.PlayerPrefs::GetInt_Injected", get_int)

    @CFUNCTYPE(None, POINTER(c_float), POINTER(c_float))
    def rotation(_source, target):
        target[0] = target[1] = target[2] = 0.
        target[3] = 1.

    register(b"UnityEngine.Quaternion::Internal_FromEulerRad_Injected", rotation)
    assembly = open_assembly(domain, path(exe))
    if not assembly:
        raise SystemExit("Mono test assembly could not be loaded")
    args = (c_char_p * (len(flags) + 2))(path(exe), *flags, None)
    status = execute(domain, assembly, len(flags) + 1, args)
finally:
    cleanup(domain)
sys.exit(status)

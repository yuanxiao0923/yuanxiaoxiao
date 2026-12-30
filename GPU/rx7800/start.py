"""Run the Radeon voice service with a clean CPU fallback process."""
from pathlib import Path
import os, subprocess, sys, traceback

home=Path(__file__).resolve().parent
args=sys.argv[1:]
if not (home/"cpu.only").exists():
    try:
        import yaml
        gpu_args=args.copy()
        idx=gpu_args.index("-c")+1
        cfg=yaml.safe_load(Path(args[idx]).read_text(encoding="utf8"))
        if cfg["custom"]["version"] not in ("v2Pro", "v2ProPlus"):
            raise RuntimeError("Unsupported Radeon voice version")
        cfg["custom"].update(device="cuda",is_half=True)
        gpu_args[idx]=str(home/"gpu.yaml")
        Path(gpu_args[idx]).write_text(yaml.safe_dump(cfg),encoding="utf8")
        cmd=[sys.executable,"-B","-u",str(home/"radeon.py"),"--warm",*gpu_args]
        code=subprocess.call(cmd,env=dict(os.environ,PYTHONIOENCODING="utf-8"))
        if code==0:
            sys.exit(0)
        print("[Radeon] Process exited",code,flush=True)
    except Exception:
        traceback.print_exc()
print("[TTS] Starting original CPU service",flush=True)
sys.exit(subprocess.call([sys.executable,"-u","api_v2.py",*args]))

"""Run GPT-SoVITS with the local Radeon runtime, leaving the CPU installation untouched."""
from pathlib import Path
import os, sys, runpy

home = Path(r"D:\GPT-SoVITS-Win\rx7800")
packages = home / "packages"
sys.path.insert(0, str(packages))
dirs = list(packages.glob("_rocm_sdk*/bin"))
handles = [os.add_dll_directory(str(d)) for d in dirs]
os.environ["PATH"] = os.pathsep.join([str(d) for d in dirs] + [os.environ["PATH"]])
os.environ.setdefault("TORCH_BLAS_PREFER_HIPBLASLT", "0")
import torch
print("torch",torch.__version__,"HIP",torch.version.hip,"available",torch.cuda.is_available(),flush=True)
if not torch.version.hip or not torch.cuda.is_available():
    raise RuntimeError("Radeon runtime unavailable")
print("GPU",torch.cuda.get_device_name(0),flush=True)
x=torch.ones((64,64),device="cuda",dtype=torch.float16)
assert (x@x)[0,0].item()==64
import torchaudio
print("torchaudio",torchaudio.__version__,flush=True)
if "--probe" in sys.argv:
    import torch.nn.functional as F
    print("conv",F.conv1d(x[None],x[:,:,None])[0,0,0].item(),flush=True)
    sys.exit(0)
sys.path.insert(0,os.getcwd())
# Windows HIP is single-process. GPT-SoVITS evaluates this default even in inference.
if not torch.distributed.is_available():
    from types import SimpleNamespace
    torch.distributed.ReduceOp = SimpleNamespace(SUM=None)
    torch.distributed.is_initialized = lambda: False
# The 2.9 wheel delegates audio I/O to TorchCodec. Read the local reference with libsndfile.
import soundfile as sf
def load_reference(path, frame_offset=0, num_frames=-1, normalize=True, channels_first=True, **kwargs):
    samples, rate = sf.read(path, start=frame_offset, frames=num_frames, dtype="float32", always_2d=True)
    return torch.from_numpy(samples.T.copy() if channels_first else samples), rate
torchaudio.load = load_reference
# MIOpen can take several seconds to tune each new sequence length on Windows.
# Use ordinary matrix products for single-group VITS convolutions instead.
from torch.nn import functional as F
from types import MethodType
def gemm_conv(self, x, weight, bias):
    k, d, s, p = self.kernel_size[0], self.dilation[0], self.stride[0], self.padding[0]
    if p:
        x = F.pad(x, (p,p))
    if k == 1:
        y = weight[:,:,0] @ x[:,:,::s]
    else:
        windows = x.unfold(2, d*(k-1)+1, s)[...,::d]
        cols = windows.transpose(2,3).flatten(1,2)
        y = weight.flatten(1) @ cols
    return y if bias is None else y + bias[None,:,None]

def gemm_transpose(self, x, output_size=None):
    if output_size is not None:
        return torch.nn.ConvTranspose1d.forward(self,x,output_size)
    k,d,s,p = self.kernel_size[0],self.dilation[0],self.stride[0],self.padding[0]
    length = (x.shape[-1]-1)*s - 2*p + d*(k-1)+1 + self.output_padding[0]
    cols = self.weight.flatten(1).T @ x
    y = F.fold(cols,(1,length),(1,k),dilation=(1,d),padding=(0,p),stride=(1,s)).squeeze(2)
    return y if self.bias is None else y + self.bias[None,:,None]

def tune(module):
    for layer in module.modules():
        if not isinstance(layer,(torch.nn.Conv1d,torch.nn.ConvTranspose1d)) or layer.groups != 1:
            continue
        if isinstance(layer,torch.nn.Conv1d) and isinstance(layer.padding,tuple) and layer.padding_mode=="zeros":
            layer._conv_forward = MethodType(gemm_conv,layer)
        elif isinstance(layer,torch.nn.ConvTranspose1d):
            layer.forward = MethodType(gemm_transpose,layer)

if "--verify" in sys.argv:
    for layer in [torch.nn.Conv1d(8,16,1),torch.nn.Conv1d(8,16,7,padding=6,dilation=2),
                  torch.nn.Conv1d(8,16,3,stride=2,padding=1),torch.nn.ConvTranspose1d(8,16,10,stride=5,padding=3,output_padding=1)]:
        a=torch.randn(2,8,231)
        expected=layer(a)
        tune(layer)
        torch.testing.assert_close(layer(a),expected)
        torch.testing.assert_close(layer.cuda().half()(a.cuda().half()).float().cpu(),expected,atol=.004,rtol=.005)
    print("verified convolutions",flush=True)
    sys.exit(0)
from tools.portable_runtime import activate
activate(change_cwd=True)
from GPT_SoVITS.TTS_infer_pack.TTS import TTS
original_load = TTS.init_vits_weights
def load_vits(self, *args, **kwargs):
    original_load(self, *args, **kwargs)
    tune(self.vits_model)
TTS.init_vits_weights = load_vits
if "--warm" not in sys.argv:
    runpy.run_path("api_v2.py",run_name="__main__")
else:
    sys.argv.remove("--warm")
    import uvicorn, numpy as np
    api = runpy.run_path("api_v2.py",run_name="radeon_api")
    pipeline = api["tts_pipeline"]
    if next(pipeline.t2s_model.parameters()).device.type != "cuda":
        raise RuntimeError("TTS failed to select HIP")
    # Use the gateway's current reference without contacting any external service.
    sys.path.append(r"D:\Mate-Engine-main\CompanionServer")
    import voice_gateway as gateway
    settings = dict(text="你好，我在呢。",text_lang=gateway.TEXT_LANG,
                    prompt_lang=gateway.PROMPT_LANG,prompt_text=gateway.PROMPT_TEXT,
                    ref_audio_path=gateway.REF_AUDIO,text_split_method="cut5",
                    speed_factor=1.1,parallel_infer=True,batch_size=1,return_fragment=True)
    chunks=list(pipeline.run(settings))
    if not chunks or max(np.abs(pcm.astype(float)).max() for sr,pcm in chunks)<10:
        raise RuntimeError("Warmup returned no valid audio")
    print("[Radeon] Warmup OK",torch.cuda.get_device_name(0),
          "allocated MiB",torch.cuda.memory_allocated()//1048576,flush=True)
    uvicorn.run(api["APP"],host=api["host"],port=api["port"],workers=1)

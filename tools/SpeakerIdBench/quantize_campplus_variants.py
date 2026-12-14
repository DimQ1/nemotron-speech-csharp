"""Variants of INT8 CAM++ tried for voice library phase 2 (cosine to the fp32 vector on 30 windows of 3 s): static QOperator / QDQ
(per channel or not, calibrated on 300 DEV windows), static QDQ with symmetric activations, dynamic. Results are in
docs/research/asr/voice-library-phase2-embedder.md. Writes F:/nemotron-speech/phase2/quant/*.onnx.
  PYTHONPATH=F:/nemotron-speech/speaker-id/pylib python quantize_campplus_variants.py
"""
import sys, numpy as np, zlib
sys.path.insert(0,''+str(__import__('pathlib').Path(__file__).parent)+'')
import spkid_common as S
from pathlib import Path
from onnxruntime.quantization import CalibrationDataReader, QuantFormat, QuantType, quantize_static, quantize_dynamic
from onnxruntime.quantization.shape_inference import quant_pre_process
import onnxruntime as ort
src=str(S.ROOT/"models"/S.MODELS["campplus_zh_en_adv"]["file"]); out=Path("F:/nemotron-speech/phase2/quant")
pre=str(out/"campplus_pre.onnx")
quant_pre_process(src, pre, skip_symbolic_shape=True)
mod=S.SpeakerModel("campplus_zh_en_adv",1)
files=sorted((S.ROOT/"cv").glob("*/*.wav")); rng=np.random.default_rng(0)
dev=[f for f in files if zlib.crc32(f.stem.encode())%2==0]; rng.shuffle(dev)
feats=[]
for f in dev:
    x=S.speech_only(S.load_wav(f))
    if len(x)<3*S.SR: continue
    st=int(rng.integers(0,len(x)-3*S.SR+1)); feats.append(mod.features(x[st:st+3*S.SR])[None])
    if len(feats)>=300: break
class R(CalibrationDataReader):
    def __init__(s): s.it=iter(feats)
    def get_next(s):
        x=next(s.it,None); return None if x is None else {mod.in_names[0]:x}
test=[mod.features(S.load_wav('F:/nemotron-speech/speaker-id/conv/cv_en_00.wav')[i*24000:i*24000+48000])[None] for i in range(30)]
def evalm(p):
    s=ort.InferenceSession(p,providers=['CPUExecutionProvider']); c=[]
    for x in test:
        a=mod.sess.run(None,{mod.in_names[0]:x})[0][0]; b=s.run(None,{mod.in_names[0]:x})[0][0]
        c.append(a@b/np.linalg.norm(a)/np.linalg.norm(b))
    return np.mean(c),np.min(c)
for name,kw in [("qop_pc",dict(quant_format=QuantFormat.QOperator,per_channel=True)),
                ("qdq_pc_pre",dict(quant_format=QuantFormat.QDQ,per_channel=True)),
                ("qdq_nopc_pre",dict(quant_format=QuantFormat.QDQ,per_channel=False)),
                ("qdq_pc_minmax_sym",dict(quant_format=QuantFormat.QDQ,per_channel=True,extra_options={"ActivationSymmetric":True}))]:
    o=str(out/f"campplus_{name}.onnx")
    try:
        quantize_static(pre,o,R(),weight_type=QuantType.QInt8,activation_type=QuantType.QInt8 if 'sym' in name else QuantType.QUInt8,**kw)
        print(name,Path(o).stat().st_size,evalm(o),flush=True)
    except Exception as e: print(name,'ERR',str(e)[:200])
# dynamic after pre-process
o=str(out/"campplus_dyn_pre.onnx"); quantize_dynamic(pre,o,weight_type=QuantType.QInt8); print('dyn_pre',evalm(o))
o=str(out/"campplus_dyn_pre_pc.onnx"); quantize_dynamic(pre,o,weight_type=QuantType.QInt8,per_channel=True); print('dyn_pre_pc',evalm(o))

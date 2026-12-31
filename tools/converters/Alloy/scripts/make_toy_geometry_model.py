"""Writes a few-KB toy model folder in the ParakeetTdtRecognizer layout that has the geometry of an alloy hybrid, for the model-free
unit tests of the recognizer: 2 feature channels (not 128), a 3-wide encoder output (not 1024), one encoder frame per 640 samples
(not 1280) and windows that must start on a 1280 grid.

  nemo128.onnx       waveforms [1,N] -> features [1,2,N/160] = (mean |x| per 160 samples, twice that)
  encoder-model.onnx features -> outputs [1,3,T/4] (average pool 4 = 640 samples; channel 0 = loudness)
  decoder_joint      token 'a'/'b' alternate on every frame whose loudness is above 0.15, blank otherwise; the duration is always 1 frame
With --language only an encoder is written that has the optional input language_vector [1,4] of GigaAM-Multilingual: the loudness is
multiplied by 1 - (weight of slot 2), so the model is deaf when it is told the second language and half deaf when it is one of two.
With --memory only an encoder is written that has the optional input heard_russian [1] of the hybrid: it hears twice as well when the input is 1, and the
last channel of every frame is 1 when anything loud is in the window (the branch flag of the hybrid).
With --rnnt only a decoder is written whose tokens have no duration, as those of an RNN-T head: one 'a' at the first loud frame after a blank state, then
blanks of one frame.
usage: make_toy_geometry_model.py <out_dir> [--language | --memory | --rnnt]"""
import json, os, sys
import numpy as np
import onnx
from onnx import TensorProto as TP, helper as h, numpy_helper as nh

out = sys.argv[1]
os.makedirs(out, exist_ok=True)
F, I = TP.FLOAT, TP.INT64


def init(name, arr):
    return nh.from_array(np.asarray(arr), name)


def save(nodes, inits, inputs, outputs, name):
    g = h.make_graph(nodes, name, inputs, outputs, inits)
    m = h.make_model(g, opset_imports=[h.make_opsetid("", 17)])
    m.ir_version = 9
    onnx.checker.check_model(m)
    onnx.save(m, os.path.join(out, name + ".onnx"))


# --- preprocessor
nodes = [
    h.make_node("Shape", ["waveforms"], ["shp"]),
    h.make_node("Gather", ["shp", "one"], ["n"], axis=0),                       # N (scalar)
    h.make_node("Div", ["n", "c160"], ["t"]),                                     # T = N // 160 (int)
    h.make_node("Mul", ["t", "c160"], ["nn"]),
    h.make_node("Unsqueeze", ["nn", "zero1"], ["nn1"]),
    h.make_node("Slice", ["waveforms", "zero1", "nn1", "one1"], ["cut"]),        # [1, T*160]
    h.make_node("Unsqueeze", ["t", "zero1"], ["t1"]),
    h.make_node("Concat", ["m1", "t1", "c160v"], ["rs"], axis=0),
    h.make_node("Reshape", ["cut", "rs"], ["blocks"]),                           # [1,T,160]
    h.make_node("Abs", ["blocks"], ["ab"]),
    h.make_node("ReduceMean", ["ab"], ["mean"], axes=[2], keepdims=0),           # [1,T]
    h.make_node("Unsqueeze", ["mean", "one1"], ["m3"]),                          # [1,1,T]
    h.make_node("Mul", ["m3", "two"], ["m3x2"]),
    h.make_node("Concat", ["m3", "m3x2"], ["features"], axis=1),                 # [1,2,T]
    h.make_node("Div", ["waveforms_lens", "c160"], ["features_lens"]),
]
save(nodes,
     [init("one", np.array(1, np.int64)), init("c160", np.array(160, np.int64)), init("zero1", np.array([0], np.int64)),
      init("one1", np.array([1], np.int64)), init("m1", np.array([1], np.int64)), init("c160v", np.array([160], np.int64)),
      init("two", np.array(2.0, np.float32))],
     [h.make_tensor_value_info("waveforms", F, [1, "N"]), h.make_tensor_value_info("waveforms_lens", I, [1])],
     [h.make_tensor_value_info("features", F, [1, 2, "T"]), h.make_tensor_value_info("features_lens", I, [1])], "nemo128")

# --- encoder
w = np.zeros((3, 2, 1), np.float32); w[0, 0, 0] = 1.0; w[1, 1, 0] = 1.0
if "--language" in sys.argv:
    nodes = [
        h.make_node("AveragePool", ["audio_signal"], ["pooled"], kernel_shape=[4], strides=[4]),
        h.make_node("Conv", ["pooled", "w"], ["plain"], kernel_shape=[1]),
        h.make_node("Gather", ["language_vector", "two_i"], ["share"], axis=1),              # [1]
        h.make_node("Sub", ["one", "share"], ["gain"]),
        h.make_node("Mul", ["plain", "gain"], ["outputs"]),
        h.make_node("Div", ["length", "four"], ["encoded_lengths"]),
    ]
    save(nodes, [init("w", w), init("four", np.array(4, np.int64)), init("two_i", np.array(2, np.int64)), init("one", np.array(1.0, np.float32)),
                 init("language_vector", np.array([[1, 0, 0, 0]], np.float32))],
         [h.make_tensor_value_info("audio_signal", F, [1, 2, "T"]), h.make_tensor_value_info("length", I, [1]), h.make_tensor_value_info("language_vector", F, [1, 4])],
         [h.make_tensor_value_info("outputs", F, [1, 3, "Tf"]), h.make_tensor_value_info("encoded_lengths", I, [1])], "encoder-model")
    sys.exit()
if "--memory" in sys.argv:
    nodes = [
        h.make_node("AveragePool", ["audio_signal"], ["pooled"], kernel_shape=[4], strides=[4]),
        h.make_node("Conv", ["pooled", "w"], ["plain"], kernel_shape=[1]),
        h.make_node("Add", ["one", "heard_russian"], ["gain"]),
        h.make_node("Mul", ["plain", "gain"], ["heard"]),
        h.make_node("Slice", ["heard", "s0", "s1", "ax1"], ["loudness"]),
        h.make_node("ReduceMax", ["loudness"], ["top"], keepdims=1),
        h.make_node("Greater", ["top", "thr"], ["loud_b"]), h.make_node("Cast", ["loud_b"], ["loud"], to=F),
        h.make_node("Mul", ["loud", "last_channel"], ["flag"]),
        h.make_node("Add", ["heard", "flag"], ["outputs"]),
        h.make_node("Div", ["length", "four"], ["encoded_lengths"]),
    ]
    save(nodes, [init("w", w), init("four", np.array(4, np.int64)), init("one", np.array(1.0, np.float32)), init("thr", np.array(0.15, np.float32)),
                 init("s0", np.array([0], np.int64)), init("s1", np.array([1], np.int64)), init("ax1", np.array([1], np.int64)),
                 init("last_channel", np.array([[[0], [0], [1]]], np.float32)), init("heard_russian", np.array([0], np.float32))],
         [h.make_tensor_value_info("audio_signal", F, [1, 2, "T"]), h.make_tensor_value_info("length", I, [1]), h.make_tensor_value_info("heard_russian", F, [1])],
         [h.make_tensor_value_info("outputs", F, [1, 3, "Tf"]), h.make_tensor_value_info("encoded_lengths", I, [1])], "encoder-model")
    sys.exit()
nodes = [
    h.make_node("AveragePool", ["audio_signal"], ["pooled"], kernel_shape=[4], strides=[4]),
    h.make_node("Conv", ["pooled", "w"], ["outputs"], kernel_shape=[1]),
    h.make_node("Div", ["length", "four"], ["encoded_lengths"]),
]
save(nodes, [init("w", w), init("four", np.array(4, np.int64))],
     [h.make_tensor_value_info("audio_signal", F, [1, 2, "T"]), h.make_tensor_value_info("length", I, [1])],
     [h.make_tensor_value_info("outputs", F, [1, 3, "Tf"]), h.make_tensor_value_info("encoded_lengths", I, [1])], "encoder-model")

if "--rnnt" in sys.argv:
    os.remove(os.path.join(out, "nemo128.onnx")), os.remove(os.path.join(out, "encoder-model.onnx"))
    nodes = [
        h.make_node("Slice", ["encoder_outputs", "s0", "s1", "ax1"], ["loud3"]),
        h.make_node("Reshape", ["loud3", "one_v"], ["loud"]),
        h.make_node("Greater", ["loud", "thr"], ["isloud"]),
        h.make_node("Reshape", ["targets", "one_v"], ["last"]),
        h.make_node("Equal", ["last", "blank_id"], ["nothing_yet"]),
        h.make_node("And", ["isloud", "nothing_yet"], ["emit"]),
        h.make_node("Where", ["emit", "token_row", "blank_row"], ["flat"]),                      # [5]
        h.make_node("Reshape", ["flat", "outshape"], ["outputs"]),
        h.make_node("Identity", ["target_length"], ["prednet_lengths"]),
        h.make_node("Identity", ["input_states_1"], ["output_states_1"]),
        h.make_node("Identity", ["input_states_2"], ["output_states_2"]),
    ]
    save(nodes,
         [init("s0", np.array([0], np.int64)), init("s1", np.array([1], np.int64)), init("ax1", np.array([1], np.int64)), init("one_v", np.array([1], np.int64)),
          init("thr", np.array(0.15, np.float32)), init("blank_id", np.array([2], np.int32)), init("outshape", np.array([1, 1, 1, 5], np.int64)),
          init("token_row", np.array([10, 0, 1, 1, -1], np.float32)), init("blank_row", np.array([0, 0, 1, -1, 1], np.float32))],     # a, b, blank | 0 or 1 frame
         [h.make_tensor_value_info("encoder_outputs", F, [1, 3, 1]), h.make_tensor_value_info("targets", TP.INT32, [1, 1]),
          h.make_tensor_value_info("target_length", TP.INT32, [1]), h.make_tensor_value_info("input_states_1", F, [2, 1, 640]),
          h.make_tensor_value_info("input_states_2", F, [2, 1, 640])],
         [h.make_tensor_value_info("outputs", F, [1, 1, 1, 5]), h.make_tensor_value_info("prednet_lengths", TP.INT32, [1]),
          h.make_tensor_value_info("output_states_1", F, [2, 1, 640]), h.make_tensor_value_info("output_states_2", F, [2, 1, 640])], "decoder_joint-model")
    sys.exit()

# --- decoder + joint (vocab: 0 '▁a', 1 'b', 2 '<blk>'; 2 duration logits)
nodes = [
    h.make_node("Slice", ["encoder_outputs", "s0", "s1", "ax1"], ["loud3"]),                    # [1,1,1] loudness channel
    h.make_node("Reshape", ["loud3", "scalar"], ["loud"]),
    h.make_node("Greater", ["loud", "thr"], ["isloud_b"]),
    h.make_node("Cast", ["isloud_b"], ["isloud"], to=F),
    h.make_node("Cast", ["targets"], ["tgt_f"], to=F),
    h.make_node("Reshape", ["tgt_f", "scalar"], ["last"]),                                       # 0 = last token was 'a'
    h.make_node("Equal", ["last", "zero_f"], ["last_is_a_b"]),
    h.make_node("Cast", ["last_is_a_b"], ["last_is_a"], to=F),
    h.make_node("Sub", ["one_f", "last_is_a"], ["last_not_a"]),
    h.make_node("Mul", ["isloud", "ten"], ["amp"]),
    h.make_node("Mul", ["amp", "last_not_a"], ["la"]),                                           # 'a' when loud and last != 'a'
    h.make_node("Mul", ["amp", "last_is_a"], ["lb"]),                                            # 'b' when loud and last == 'a'
    h.make_node("Unsqueeze", ["la", "ax0"], ["la1"]), h.make_node("Unsqueeze", ["lb", "ax0"], ["lb1"]),
    h.make_node("Concat", ["la1", "lb1", "blank", "dur0", "dur1"], ["flat"], axis=0),           # [5]
    h.make_node("Reshape", ["flat", "outshape"], ["outputs"]),                                   # [1,1,1,5]
    h.make_node("Identity", ["target_length"], ["prednet_lengths"]),
    h.make_node("Identity", ["input_states_1"], ["output_states_1"]),
    h.make_node("Identity", ["input_states_2"], ["output_states_2"]),
]
save(nodes,
     [init("s0", np.array([0], np.int64)), init("s1", np.array([1], np.int64)), init("ax1", np.array([1], np.int64)), init("ax0", np.array([0], np.int64)),
      init("scalar", np.array([], np.int64)), init("thr", np.array(0.15, np.float32)), init("zero_f", np.array(0.0, np.float32)),
      init("one_f", np.array(1.0, np.float32)), init("ten", np.array(10.0, np.float32)), init("blank", np.array([1.0], np.float32)),
      init("dur0", np.array([-1.0], np.float32)), init("dur1", np.array([1.0], np.float32)), init("outshape", np.array([1, 1, 1, 5], np.int64))],
     [h.make_tensor_value_info("encoder_outputs", F, [1, 3, 1]), h.make_tensor_value_info("targets", TP.INT32, [1, 1]),
      h.make_tensor_value_info("target_length", TP.INT32, [1]), h.make_tensor_value_info("input_states_1", F, [2, 1, 640]),
      h.make_tensor_value_info("input_states_2", F, [2, 1, 640])],
     [h.make_tensor_value_info("outputs", F, [1, 1, 1, 5]), h.make_tensor_value_info("prednet_lengths", TP.INT32, [1]),
      h.make_tensor_value_info("output_states_1", F, [2, 1, 640]), h.make_tensor_value_info("output_states_2", F, [2, 1, 640])], "decoder_joint-model")

with open(os.path.join(out, "vocab.txt"), "w", encoding="utf-8", newline="\n") as f:
    f.write("▁a 0\nb 1\n<blk> 2\n")
json.dump({"model_type": "toy-geometry", "features_size": 2, "max_tokens_per_step": 10, "encoder_frame_samples": 640, "window_align_samples": 1280},
          open(os.path.join(out, "config.json"), "w"), indent=2)
print(sorted(os.listdir(out)))

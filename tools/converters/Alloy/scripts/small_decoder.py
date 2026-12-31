"""The decoder of the hybrid, smaller and for many frames at a time.

decoder_joint-model.onnx of the hybrid builder is fp32 and takes one frame per run.  This writes
  - the matrices of the Parakeet joint in 8 bits (MatMulNBits, blocks of 32, accuracy_level 4),
  - both word tables in 8 bits with a scale per row,
  - a frame axis in encoder_outputs [1, 1025, frames] and outputs [1, frames, 1, n]: the recognizer then looks at all frames behind a blank in one run.
79 -> 44 MB; 12 frames of the Parakeet branch take 4 ms instead of 30 to 50, of the Russian one 1 to 2 instead of 3 to 5.  4 bits for the joint
(41 MB) changed more words of short English clips (docs/research/asr/hybrid-early-fork.md).

usage: python small_decoder.py <decoder_joint-model.onnx> <new decoder_joint-model.onnx>
"""
import sys

import numpy as np
import onnx
from onnx import helper as h
from onnx import numpy_helper as nh

BLOCK = 32


def fresh(nodes):
    """copies: extending a protobuf list copies its items, so nodes changed afterwards would be lost"""
    return [onnx.NodeProto.FromString(n.SerializeToString()) for n in nodes]


def subgraphs(node):
    return [a.g for a in node.attribute if a.type == onnx.AttributeProto.GRAPH]


class Decoder:
    def __init__(self, model):
        self.g = model.graph
        self.init = {i.name: i for i in self.g.initializer}
        self.unused = set()

    def add(self, name, value):
        self.g.initializer.append(nh.from_array(value, name))
        return name

    def matrix(self, n):
        """x @ W in fp32 -> MatMulNBits, 8 bits"""
        name = n.input[1]
        w = nh.to_array(self.init[name]).T
        rows, columns = w.shape
        blocks = w.reshape(rows, -1, BLOCK)
        scale = np.abs(blocks).max(2) / 127
        scale[scale == 0] = 1
        codes = (np.clip(np.round(blocks / scale[..., None]), -128, 127) + 128).astype(np.uint8)
        self.unused.add(name)
        inputs = [n.input[0], self.add(name + "_Q8", codes), self.add(name + "_scales", scale.astype(np.float32))]
        return [h.make_node("MatMulNBits", inputs, list(n.output), name=n.name + "_Q8", domain="com.microsoft", K=columns, N=rows, bits=8,
                            block_size=BLOCK, accuracy_level=4)]

    def table(self, n):
        """a word table: the row in 8 bits times its scale"""
        name, out = n.input[0], n.output[0]
        w = nh.to_array(self.init[name])
        scale = np.abs(w).max(1, keepdims=True) / 127
        scale[scale == 0] = 1
        self.unused.add(name)
        codes = self.add(name + "_Q8", np.clip(np.round(w / scale), -127, 127).astype(np.int8))
        return [h.make_node("Gather", [codes, n.input[1]], [out + "_codes"], axis=0),
                h.make_node("Gather", [self.add(name + "_scales", scale.astype(np.float32)), n.input[1]], [out + "_scale"], axis=0),
                h.make_node("Cast", [out + "_codes"], [out + "_float"], to=onnx.TensorProto.FLOAT),
                h.make_node("Mul", [out + "_float", out + "_scale"], [out])]

    def compress(self, graph):
        nodes = []
        for n in graph.node:
            for inner in subgraphs(n):
                self.compress(inner)
            if n.op_type == "MatMul" and n.name.startswith("pd_/joint"):
                nodes += self.matrix(n)
            elif n.op_type == "Gather" and n.input[0] in self.init and n.input[0].endswith("embed.weight"):
                nodes += self.table(n)
            else:
                nodes.append(n)
        nodes = fresh(nodes)
        del graph.node[:]
        graph.node.extend(nodes)

    def many_frames(self):
        """the constant columns both branches add to their scores get the frame axis of the input"""
        at = next(i for i, n in enumerate(self.g.node) if n.op_type == "If")
        one, two, three = (self.add(f"frames_{i}", np.array([i], np.int64)) for i in (1, 2, 3))
        reach = [h.make_node("Shape", ["encoder_outputs"], ["frames_shape"]), h.make_node("Slice", ["frames_shape", two, three], ["frames_count"]),
                 h.make_node("Concat", [one, "frames_count", one, one], ["frames_reach"], axis=0)]
        for branch in subgraphs(self.g.node[at]):
            nodes = []
            for n in branch.node:
                if n.op_type == "Concat" and n.output[0] in ("m_vec_p", "m_vec_g"):
                    for name in dict.fromkeys(i for i in n.input if i in self.init):
                        nodes.append(h.make_node("Expand", [name, "frames_reach"], [name + "_frames"]))
                    for k, name in enumerate(n.input):
                        if name in self.init:
                            n.input[k] = name + "_frames"
                nodes.append(n)
                if "gd_outputs" in n.output:                                    # [1, 1, frames, n] -> [1, frames, 1, n]
                    n.output[0] = "gd_outputs_joint"
                    nodes.append(h.make_node("Transpose", ["gd_outputs_joint"], ["gd_outputs"], perm=[0, 2, 1, 3]))
            nodes = fresh(nodes)
            del branch.node[:]
            branch.node.extend(nodes)
        nodes = fresh(self.g.node)
        del self.g.node[:]
        self.g.node.extend(nodes[:at] + reach + nodes[at:])
        for value, axis in ((self.g.input[0], 2), (self.g.output[0], 1)):
            size = value.type.tensor_type.shape.dim[axis]
            size.ClearField("dim_value")
            size.dim_param = "frames"


def main():
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    model = onnx.load(sys.argv[1])
    decoder = Decoder(model)
    decoder.compress(model.graph)
    decoder.many_frames()
    kept = [i for i in model.graph.initializer if i.name not in decoder.unused]
    del model.graph.initializer[:]
    model.graph.initializer.extend(kept)
    if not any(o.domain == "com.microsoft" for o in model.opset_import):
        model.opset_import.append(h.make_opsetid("com.microsoft", 1))
    onnx.checker.check_model(model)
    onnx.save(model, sys.argv[2])


if __name__ == "__main__":
    main()

#!/usr/bin/env python3
"""Filtro de qualidade das fotos de referência dos packs (animal vivo, visível e em primeiro plano).

Usa um CLIP genérico (Xenova/clip-vit-base-patch32, ONNX) com frases em inglês ("zero-shot").
Este script faz duas coisas:
  textos : gera os vetores das frases (o gerador em C# só precisa deles, não do codificador de texto);
  diag   : classifica as fotos guardadas em packs já publicados, para calibrar frases e limites.

Os grupos "ruins" e o grupo "bom" ficam em GROUPS. O C# aplica a mesma regra (ver ImageFilter.cs):
  - softmax entre os grupos (o logit do grupo é o maior logit entre as frases dele, vezes 100);
  - rejeita quando o grupo mais provável é um grupo ruim e a probabilidade dele passa do limite.
"""
import argparse
import csv
import io
import json
import math
import os
import sys
import zipfile

import numpy as np

# Grupos e frases. "bom" = animal vivo visível. Os demais são motivos de rejeição.
GROUPS = {
    "bom": [
        "a photo of an animal",
        "a close-up photo of a wild animal",
        "a photo of a living animal in its natural habitat",
        "a photo of a bird",
        "a photo of a mammal",
        "a photo of a reptile",
        "a photo of a frog",
        "a photo of an insect",
        "a photo of a spider",
    ],
    "morto": [
        "a photo of a dead animal",
        "roadkill on the road",
        "a carcass lying on the ground",
        "a dead bird on the ground",
        "an animal body with exposed organs and blood",
        "an injured bleeding animal",
    ],
    "pegada": [
        "animal footprints in mud",
        "paw prints in sand",
        "a track left by an animal on the ground",
        "a photo of a footprint",
    ],
    "ossos": [
        "a skull",
        "animal bones and a skeleton",
        "a fossil embedded in rock",
    ],
    "fezes": [
        "animal droppings",
        "a photo of feces on the ground",
    ],
    "especime": [
        "a museum specimen pinned on a board",
        "a stuffed taxidermy animal",
        "an animal preserved in a jar",
        "a specimen on a white background with a ruler and a label",
    ],
    "desenho": [
        "a drawing",
        "an illustration",
        "a map",
        "a diagram",
        "a painting",
        "a screenshot with text",
    ],
    "sem_animal": [
        "a landscape with no animal",
        "a photo of trees and plants",
        "a photo of the sky",
        "a photo of a flower",
        "a photo of a person",
    ],
    "distante": [
        "a photo where an animal is barely visible, far away and tiny",
        "a blurry photo of a tiny animal far away in the trees",
    ],
}
LOGIT_SCALE = 100.0
# Limites calibrados com 4.081 fotos dos packs publicados (folhas de contato conferidas à mão):
# acima deles quase tudo que o grupo pegou era realmente do tipo; abaixo, aparecem cobras no chão
# "viradas" em pegada e animais vivos "viradas" em mortos.
REJECT = {"morto": 0.50, "pegada": 0.60, "ossos": 0.50, "fezes": 0.45, "especime": 0.50, "desenho": 0.35, "sem_animal": 0.45}
MIN_GOOD = 0.15      # probabilidade mínima do grupo "bom" (animal visível e em primeiro plano) para entrar sem sobra
MIN_KEEP = 8         # espécies com poucas fotos boas completam com as melhores restantes até este número
MIN_LUMINANCE = 15.0 # fotos quase pretas são descartadas
MEAN = np.array([0.48145466, 0.4578275, 0.40821073], dtype=np.float32)
STD = np.array([0.26862954, 0.26130258, 0.27577711], dtype=np.float32)


def preprocess(image):
    """Mesmo cálculo do ImageEncoder: lado menor em 224 e recorte central."""
    from PIL import Image

    image = image.convert("RGB")
    w, h = image.size
    scale = 224 / min(w, h)
    nw, nh = max(224, round(w * scale)), max(224, round(h * scale))
    image = image.resize((nw, nh), Image.BICUBIC)
    left, top = (nw - 224) // 2, (nh - 224) // 2
    image = image.crop((left, top, left + 224, top + 224))
    arr = (np.asarray(image, dtype=np.float32) / 255.0 - MEAN) / STD
    return arr.transpose(2, 0, 1)[None].astype(np.float32)


def normalize(v):
    v = np.asarray(v, dtype=np.float32)
    n = np.linalg.norm(v, axis=-1, keepdims=True)
    return v / np.maximum(n, 1e-9)


def session(path):
    import onnxruntime as ort

    s = ort.InferenceSession(path, providers=["CPUExecutionProvider"])
    print(f"{os.path.basename(path)}: entradas {[(i.name, i.shape, i.type) for i in s.get_inputs()]} saídas {[(o.name, o.shape) for o in s.get_outputs()]}", file=sys.stderr)
    return s


def embed_texts(models, out):
    from tokenizers import Tokenizer

    import tokenizers

    tok = Tokenizer.from_file(os.path.join(models, "tokenizer.json"))
    print("tokenizers", getattr(tokenizers, "__version__", "?"), [n for n in dir(tok) if not n.startswith("_")], file=sys.stderr)
    sess = session(os.path.join(models, "text_model.onnx"))
    names = [i.name for i in sess.get_inputs()]
    result = {"scale": LOGIT_SCALE, "reject": REJECT, "min_good": MIN_GOOD, "min_keep": MIN_KEEP,
              "min_luminance": MIN_LUMINANCE, "groups": {}}
    for group, prompts in GROUPS.items():
        vectors = []
        for prompt in prompts:
            raw = tok.encode(prompt).ids[:77]
            # Preenche com o token de fim de texto (49407); o modelo usa a primeira ocorrência do maior id.
            ids = np.array([raw + [49407] * (77 - len(raw))], dtype=np.int64)
            feeds = {names[0]: ids}
            if len(names) > 1:
                feeds[names[1]] = np.ones_like(ids)
            outputs = sess.run(None, feeds)
            # "text_embeds" é a primeira saída no export do Xenova (CLIPTextModelWithProjection).
            vec = normalize(outputs[0][0])
            vectors.append([round(float(x), 6) for x in vec])
        result["groups"][group] = {"prompts": prompts, "vectors": vectors}
    with open(out, "w", encoding="utf-8") as f:
        json.dump(result, f, ensure_ascii=False)
    print(f"Vetores de texto gravados em {out}: {sum(len(g['vectors']) for g in result['groups'].values())} frases.", file=sys.stderr)


def load_texts(path):
    data = json.load(open(path, encoding="utf-8"))
    return {g: normalize(np.array(v["vectors"], dtype=np.float32)) for g, v in data["groups"].items()}, data["scale"]


def classify(image_vec, texts, scale):
    """Retorna (probabilidades por grupo, grupo mais provável)."""
    logits = {g: float(scale * np.max(vecs @ image_vec)) for g, vecs in texts.items()}
    m = max(logits.values())
    exp = {g: math.exp(l - m) for g, l in logits.items()}
    total = sum(exp.values())
    probs = {g: e / total for g, e in exp.items()}
    return probs, max(probs, key=probs.get)


def sharpness(image):
    """Variância do laplaciano em 256 px, tons de cinza (foco)."""
    from PIL import Image

    g = image.convert("L")
    w, h = g.size
    s = 256 / max(w, h)
    if s < 1:
        g = g.resize((max(8, round(w * s)), max(8, round(h * s))), Image.BILINEAR)
    a = np.asarray(g, dtype=np.float32)
    lap = a[1:-1, :-2] + a[1:-1, 2:] + a[:-2, 1:-1] + a[2:, 1:-1] - 4 * a[1:-1, 1:-1]
    return float(lap.var())


def read_embeddings(z, entries):
    """Lê embeddings.bin do formato 3: por espécie, vetores das fotos guardadas + soma dos extras."""
    raw = z.read("embeddings.bin")
    import struct

    magic, version, count, per_species, dim = struct.unpack("<4siiii", raw[:20])
    assert magic == b"FLPK", magic
    pos = 20
    out = []
    for entry in entries:
        n = len(entry["References"])
        refs = np.frombuffer(raw, dtype="<f4", count=n * dim, offset=pos).reshape(n, dim)
        pos += n * dim * 4
        extra = None
        if version == 3:
            extra = np.frombuffer(raw, dtype="<f4", count=dim, offset=pos)
            pos += dim * 4
        out.append((refs, extra, entry.get("ExtraSamples", 0)))
    return out


def diag(models, texts_path, packs, out):
    from PIL import Image

    texts, scale = load_texts(texts_path)
    vision = session(os.path.join(models, "vision_model.onnx"))
    input_name = vision.get_inputs()[0].name
    rows = []
    for pack in packs:
        z = zipfile.ZipFile(pack)
        entries = json.loads(z.read("species.json"))
        embeddings = read_embeddings(z, entries)
        for entry, (refs, extra, extra_n) in zip(entries, embeddings):
            total = refs.sum(axis=0) + (extra if extra is not None else 0)
            centroid = normalize(total)
            for ref, vec in zip(entry["References"], refs):
                image = Image.open(io.BytesIO(z.read(ref["File"])))
                img_vec = normalize(vision.run(None, {input_name: preprocess(image)})[0][0])
                probs, top = classify(img_vec, texts, scale)
                rows.append({
                    "pack": os.path.basename(pack), "species": entry["Species"]["ScientificName"],
                    "file": ref["File"], "top": top, "p_bom": round(probs["bom"], 3),
                    **{f"p_{g}": round(p, 3) for g, p in probs.items() if g != "bom"},
                    "cos_media": round(float(np.dot(normalize(vec), centroid)), 3),
                    "foco": round(sharpness(image), 1), "w": image.width, "h": image.height, "extra": extra_n,
                })
    with open(out, "w", newline="", encoding="utf-8") as f:
        w = csv.DictWriter(f, fieldnames=list(rows[0].keys()))
        w.writeheader()
        w.writerows(rows)
    tops = {}
    for r in rows:
        tops[r["top"]] = tops.get(r["top"], 0) + 1
    print("Resumo (grupo mais provável):", json.dumps(tops, ensure_ascii=False), file=sys.stderr)


def main():
    p = argparse.ArgumentParser()
    sub = p.add_subparsers(dest="cmd", required=True)
    t = sub.add_parser("textos")
    t.add_argument("--models", required=True)
    t.add_argument("--out", required=True)
    d = sub.add_parser("diag")
    d.add_argument("--models", required=True)
    d.add_argument("--texts", required=True)
    d.add_argument("--out", required=True)
    d.add_argument("packs", nargs="+")
    a = p.parse_args()
    if a.cmd == "textos":
        embed_texts(a.models, a.out)
    else:
        diag(a.models, a.texts, a.packs, a.out)


if __name__ == "__main__":
    main()

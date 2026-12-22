#!/usr/bin/env python3
"""Monta FaunaPackBuilder/Data/tracos.tsv.gz com massa, comprimento e tipo de dieta por espécie.

Fontes abertas (domínio público / CC0): EltonTraits 1.0 (aves e mamíferos), PanTHERIA (mamíferos),
Amniote life-history database (aves, mamíferos e répteis), AmphiBIO (anfíbios) e ReptTraits (répteis).
Uso: gerar_tracos.py <saida.tsv.gz> [lista_de_especies.tsv_para_relatorio]
     gerar_tracos.py --selftest
"""
import csv, gzip, io, json, re, sys, urllib.request, zipfile, collections

def get(url):
    req = urllib.request.Request(url, headers={"User-Agent": "biodex-tracos"})
    with urllib.request.urlopen(req, timeout=300) as r:
        return r.read()

def num(value):
    if value is None:
        return None
    text = str(value).strip()
    if text in ("", "NA", "NaN", "nan", "-999", "-999.0", "None"):
        return None
    try:
        number = float(text.replace(",", "."))
    except ValueError:
        return None
    return None if number <= 0 else number

def rows_from_text(text, sep):
    return list(csv.DictReader(io.StringIO(text), delimiter=sep))

# ---------- dieta ----------
ITEM_PT = {"inv": "invertebrados", "vert": "vertebrados", "fish": "peixes", "scav": "carniça",
           "fruit": "frutas", "nect": "néctar", "seed": "sementes", "plant": "folhas e plantas"}

def diet_from_percentages(p):
    """p: dict com inv, vert, fish, scav, fruit, nect, seed, plant (percentuais de 0 a 100)."""
    animal = p["inv"] + p["vert"] + p["fish"] + p["scav"]
    plant = p["fruit"] + p["nect"] + p["seed"] + p["plant"]
    total = animal + plant
    if total <= 0:
        return ""
    animal_pct, plant_pct = animal * 100 / total, plant * 100 / total
    def top(keys, n):
        ranked = sorted(((p[k], k) for k in keys if p[k] > 0), reverse=True)
        return [ITEM_PT[k] for _, k in ranked[:n]]
    if animal_pct >= 80:
        main = top(["inv", "vert", "fish", "scav"], 2)
        # só detalha quando o item principal é claro (>= 50% da dieta total)
        strong = [ITEM_PT[k] for k in ("inv", "vert", "fish", "scav") if p[k] * 100 / total >= 50]
        return "Carnívoro" + (f" ({strong[0]})" if strong else (f" ({' e '.join(main)})" if len(main) == 2 else ""))
    if plant_pct >= 80:
        strong = [ITEM_PT[k] for k in ("fruit", "nect", "seed", "plant") if p[k] * 100 / total >= 50]
        main = top(["fruit", "nect", "seed", "plant"], 2)
        return "Herbívoro" + (f" ({strong[0]})" if strong else (f" ({' e '.join(main)})" if len(main) == 2 else ""))
    main = top(["inv", "vert", "fish", "scav", "fruit", "nect", "seed", "plant"], 2)
    return "Onívoro" + (f" ({' e '.join(main)})" if main else "")

def diet_from_flags(animal_items, plant_items):
    if animal_items and not plant_items:
        return "Carnívoro (" + " e ".join(animal_items) + ")"
    if plant_items and not animal_items:
        return "Herbívoro (" + " e ".join(plant_items) + ")"
    if animal_items and plant_items:
        return "Onívoro"
    return ""

def diet_reptile(diet, comments, order, suborder):
    d = (diet or "").strip().lower()
    c = (comments or "").lower()
    label = {"carnivorous": "Carnívoro", "herbivorous": "Herbívoro", "omnivorous": "Onívoro"}.get(d, "")
    if label == "Carnívoro":
        found = []
        if re.search(r"arthropod|insect|spider|ant\b|ants\b|beetle|termite|invertebrate|worm|snail|mollus|crustacea|centipede|scorpion", c):
            found.append("invertebrados")
        if re.search(r"\bfish", c):
            found.append("peixes")
        if re.search(r"mammal|bird|reptile|lizard|snake|frog|amphibian|vertebrate|rodent|\beggs?\b|anuran|toad|small prey", c):
            found.append("vertebrados")
        if 1 <= len(found) <= 2:
            label += " (" + " e ".join(found) + ")"
    if not label:
        if (suborder or "").strip().lower() == "serpentes":
            label = "Carnívoro"
        elif (order or "").strip().lower() == "crocodylia":
            label = "Carnívoro (vertebrados)"
    return label

# ---------- fontes ----------
def load_elton(file_id, group, out):
    text = get(f"https://ndownloader.figshare.com/files/{file_id}").decode("latin-1")
    for r in rows_from_text(text, "\t"):
        name = (r.get("Scientific") or "").strip().lower()
        if not name:
            continue
        p = {"inv": num(r.get("Diet-Inv")) or 0, "vert": sum(num(r.get(k)) or 0 for k in ("Diet-Vend", "Diet-Vect", "Diet-Vunk")),
             "fish": num(r.get("Diet-Vfish")) or 0, "scav": num(r.get("Diet-Scav")) or 0, "fruit": num(r.get("Diet-Fruit")) or 0,
             "nect": num(r.get("Diet-Nect")) or 0, "seed": num(r.get("Diet-Seed")) or 0, "plant": num(r.get("Diet-PlantO")) or 0}
        e = out.setdefault(name, {"g": group})
        e["mass_g"] = num(r.get("BodyMass-Value"))
        e["diet"] = diet_from_percentages(p)

def load_pantheria(out):
    raw = get("https://ndownloader.figshare.com/files/5604752")
    z = zipfile.ZipFile(io.BytesIO(raw))
    name = [n for n in z.namelist() if "WR05" in n and n.endswith(".txt")][0]
    rows = rows_from_text(z.read(name).decode("utf-8", "replace"), "\t")
    mass_col = next(c for c in rows[0] if "AdultBodyMass_g" in c)
    len_col = next(c for c in rows[0] if "HeadBodyLen_mm" in c)
    bin_col = next(c for c in rows[0] if "Binomial" in c)
    for r in rows:
        n = (r.get(bin_col) or "").strip().lower()
        if not n:
            continue
        e = out.setdefault(n, {"g": "M"})
        e.setdefault("mass_g", None)
        if not e.get("mass_g"):
            e["mass_g"] = num(r.get(mass_col))
        e["len_mm"] = num(r.get(len_col))

def load_amniote(out):
    meta = json.loads(get("https://api.figshare.com/v2/articles/3563457"))
    files = meta.get("files", [])
    print("Amniote arquivos:", [(f["name"], f["size"]) for f in files])
    target = next((f for f in files if "Amniote_Database" in f["name"] and "Reference" not in f["name"]), None) or \
             next((f for f in files if f["name"].lower().endswith(".zip")), None)
    if not target:
        print("Amniote: arquivo não encontrado"); return
    raw = get(target["download_url"])
    if raw[:2] == b"PK":
        z = zipfile.ZipFile(io.BytesIO(raw))
        names = [n for n in z.namelist() if n.endswith("Amniote_Database_Aug_2015.csv")]
        print("Amniote zip:", z.namelist()[:12])
        if not names:
            return
        raw = z.read(names[0])
    rows = rows_from_text(raw.decode("utf-8", "replace"), ",")
    print("Amniote colunas:", list(rows[0].keys()))
    for r in rows:
        cls = (r.get("class") or "").strip()
        group = {"Aves": "A", "Mammalia": "M", "Reptilia": "R"}.get(cls)
        if not group:
            continue
        n = f"{(r.get('genus') or '').strip()} {(r.get('species') or '').strip()}".lower()
        e = out.setdefault(n, {"g": group})
        mass = num(r.get("adult_body_mass_g"))
        svl_cm = num(r.get("adult_svl_cm"))
        if mass and not e.get("mass_g"):
            e["mass_g"] = mass
        if svl_cm and not e.get("len_mm"):
            e["len_mm"] = svl_cm * 10

def load_amphibio(out):
    z = zipfile.ZipFile(io.BytesIO(get("https://ndownloader.figshare.com/files/8828578")))
    rows = rows_from_text(z.read("AmphiBIO_v1.csv").decode("utf-8", "replace"), ",")
    for r in rows:
        n = (r.get("Species") or "").strip().lower()
        if not n:
            continue
        e = out.setdefault(n, {"g": "N"})
        e["mass_g"] = num(r.get("Body_mass_g"))
        e["len_mm"] = num(r.get("Body_size_mm"))
        animal = [x for k, x in (("Arthro", "artrópodes"), ("Vert", "vertebrados")) if num(r.get(k))]
        plant = [x for k, x in (("Leaves", "folhas"), ("Flowers", "flores"), ("Seeds", "sementes"), ("Fruits", "frutas")) if num(r.get(k))]
        e["diet"] = diet_from_flags(animal, plant) or "Carnívoro (invertebrados)"  # anfíbios adultos são predadores

def load_repttraits(out):
    import openpyxl
    open("rept.xlsx", "wb").write(get("https://ndownloader.figshare.com/files/45408133"))
    ws = openpyxl.load_workbook("rept.xlsx", read_only=True, data_only=True)["Data"]
    it = ws.iter_rows(values_only=True)
    head = [str(h).strip() if h else "" for h in next(it)]
    col = {h: i for i, h in enumerate(head)}
    tl = next(h for h in head if h.startswith("Maximum total length"))
    svl = next(h for h in head if h.startswith("Maximum length (\"SVL\""))
    mass = "Maximum body mass (g)"
    for row in it:
        n = str(row[col["Species"]] or "").strip().lower()
        if not n:
            continue
        g = lambda h: row[col[h]] if h in col and col[h] < len(row) else None
        e = out.setdefault(n, {"g": "R"})
        e["mass_g"] = num(g(mass))
        e["len_mm"] = num(g(tl)) or num(g(svl))
        e["max"] = 1
        e["diet"] = diet_reptile(g("Diet"), g("Diet: comments"), g("Order"), g("Suborder"))

def build():
    out = {}
    # Ordem importa: bases específicas por último sobrescrevem os campos que preenchem, mas só com valor.
    sources = [("Amniote", load_amniote), ("PanTHERIA", load_pantheria),
               ("Elton aves", lambda o: load_elton(5631081, "A", o)), ("Elton mamíferos", lambda o: load_elton(5631084, "M", o)),
               ("AmphiBIO", load_amphibio), ("ReptTraits", load_repttraits)]
    for label, fn in sources:
        before = len(out)
        try:
            fn(out)
            print(f"{label}: ok (+{len(out) - before} espécies, total {len(out)})")
        except Exception as ex:  # uma fonte fora do ar não derruba as outras
            print(f"{label}: ERRO {ex!r}")
    return out

def write(out, path):
    with gzip.open(path, "wt", encoding="utf-8", newline="") as f:
        f.write("name\tgroup\tmass_g\tlength_mm\tdiet\tmax\n")
        for name in sorted(out):
            e = out[name]
            mass, length, diet = e.get("mass_g"), e.get("len_mm"), e.get("diet") or ""
            if not (mass or length or diet):
                continue
            f.write(f"{name}\t{e['g']}\t{round(mass, 3) if mass else ''}\t{round(length, 1) if length else ''}\t{diet}\t{e.get('max', 0)}\n")

def report(out, lista):
    alvo = {}
    for line in open(lista, encoding="utf-8"):
        n, g = line.rstrip("\n").split("\t")
        alvo[n.lower()] = g
    stats = collections.defaultdict(collections.Counter)
    for n, g in alvo.items():
        e = out.get(n, {})
        stats[g]["total"] += 1
        stats[g]["na_base"] += 1 if n in out else 0
        stats[g]["massa"] += 1 if e.get("mass_g") else 0
        stats[g]["comprimento"] += 1 if e.get("len_mm") else 0
        stats[g]["dieta"] += 1 if e.get("diet") else 0
    for g, c in stats.items():
        print(g, dict(c))
    amostra = [n for n in alvo][:0]
    for n in ("panthera onca", "puma concolor", "tapirus terrestris", "chrysocyon brachyurus", "bothrops jararaca", "boa constrictor", "rhinella granulosa", "turdus rufiventris", "harpia harpyja"):
        print(n, out.get(n))

def selftest():
    assert diet_from_percentages({"inv": 0, "vert": 90, "fish": 10, "scav": 0, "fruit": 0, "nect": 0, "seed": 0, "plant": 0}) == "Carnívoro (vertebrados)"
    assert diet_from_percentages({"inv": 100, "vert": 0, "fish": 0, "scav": 0, "fruit": 0, "nect": 0, "seed": 0, "plant": 0}) == "Carnívoro (invertebrados)"
    assert diet_from_percentages({"inv": 0, "vert": 0, "fish": 0, "scav": 0, "fruit": 100, "nect": 0, "seed": 0, "plant": 0}) == "Herbívoro (frutas)"
    assert diet_from_percentages({"inv": 30, "vert": 0, "fish": 0, "scav": 0, "fruit": 40, "nect": 0, "seed": 30, "plant": 0}).startswith("Onívoro")
    assert diet_from_percentages({k: 0 for k in ("inv", "vert", "fish", "scav", "fruit", "nect", "seed", "plant")}) == ""
    assert diet_from_flags(["artrópodes"], []) == "Carnívoro (artrópodes)"
    assert diet_from_flags([], ["frutas"]) == "Herbívoro (frutas)"
    assert diet_from_flags(["artrópodes"], ["frutas"]) == "Onívoro"
    assert diet_reptile("", "", "Squamata", "Serpentes") == "Carnívoro"
    assert diet_reptile("Carnivorous", "Arthropods (insects)", "Squamata", "Sauria") == "Carnívoro (invertebrados)"
    assert diet_reptile("", "", "Squamata", "Sauria") == ""
    assert num("-999") is None and num("NA") is None and num("12,5") == 12.5
    print("selftest ok")

if __name__ == "__main__":
    if len(sys.argv) > 1 and sys.argv[1] == "--selftest":
        selftest(); sys.exit(0)
    selftest()
    data = build()
    write(data, sys.argv[1])
    if len(sys.argv) > 2:
        report(data, sys.argv[2])

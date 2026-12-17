#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
Zkompiluje český graf povelů pro Vosk nad nezměněným akustickým modelem
vosk-model-small-cs-0.4-rhasspy (MIT).

PŮVOD: upraveno ze skriptu vedoucího práce
(ZCU-KPV/Mini_AI_Project, Tools/OfflineVoice/compile_czech_graph.py,
commit 19a56fd, 8. 10. 2026). Jádro kompilace je jeho. Změny:

  * vlastní slovník a nápovědy (cs-slovnik.txt, cs-napovedy.txt);
  * vyhozená logika pro čísla, písmena a ID — ta patří k jeho aplikaci
    (body a kabely s čísly) a s naším slovníkem by kompilace spadla na
    číslovce, kterou tu nemáme;
  * všechny textové soubory se čtou a píšou jako UTF-8. Na Windows je
    výchozí kódování cp1250 a česká slova by se bez toho rozsypala.

Závislosti jen pro kompilaci (do brýlí se nedostanou):
kaldifst==1.8.0, kaldi-active-grammar==3.2.0, phonemizer, espeakng-loader.

Použití: python kompilovat_graf.py PUVODNI_MODEL VYSTUPNI_MODEL PRACOVNI_SLOZKA
"""
from pathlib import Path
import collections
import contextlib
import importlib.util
import io
import json
import math
import os
import shutil
import subprocess
import sys
import urllib.request

ZDE = Path(__file__).resolve().parent
UTF8 = "utf-8"


def jen_kompilace(config_path):
    # Kompilátor běží ve vlastním procesu: OpenFst v kaldifst a v
    # kaldi-active-grammar mají různé binární rozhraní a ve stejném
    # procesu by se pohádaly.
    from kaldi_active_grammar.wrapper import KaldiAgfCompiler
    config = json.loads(Path(config_path).read_text(encoding=UTF8))
    kompilator = KaldiAgfCompiler(config)
    kompilator.compile_graph(config, grammar_fst_file=str(Path(config_path).parent / "G.fst"))
    kompilator.destroy()
    if not Path(config["hclg_wxfilename"]).is_file():
        raise RuntimeError("Kompilace grafu selhala")


def nacti_slova(soubor):
    slova = set()
    for radek in (ZDE / soubor).read_text(encoding=UTF8).splitlines():
        slova.update(radek.split("#")[0].split())
    return slova


def postav(zaklad, cil, prace):
    import kaldifst
    import kaldi_active_grammar
    import espeakng_loader
    from phonemizer.backend import EspeakBackend
    from phonemizer.backend.espeak.wrapper import EspeakWrapper
    from phonemizer.separator import Separator

    prace.mkdir(parents=True, exist_ok=True)
    cil.mkdir(parents=True, exist_ok=True)

    # Rozhodovací strom a tabulka fonémů ve zipu modelu nejsou. Pevný commit
    # zaručuje, že se postaví vždy totéž.
    zdroj = ("https://raw.githubusercontent.com/rhasspy/cs_kaldi-rhasspy/"
             "f8079c50e3f07a61e3435dbfa937f5baaf77b410/acoustic_model/")
    for jmeno, cesta in [("tree", "model/tree"), ("phones.txt", "base_graph/phones.txt")]:
        if not (prace / jmeno).exists():
            (prace / jmeno).write_bytes(urllib.request.urlopen(zdroj + cesta).read())

    slovnik = nacti_slova("cs-slovnik.txt")

    # Výslovnosti, které model zná sám.
    zname = collections.defaultdict(list)
    for radek in (zaklad / "graph/phones/align_lexicon.txt").read_text(encoding=UTF8).splitlines():
        slovo, _, *fonemy = radek.split()
        if fonemy not in zname[slovo]:
            zname[slovo].append(fonemy)

    # Ostatní dovysloví espeak.
    os.environ["ESPEAK_DATA_PATH"] = espeakng_loader.get_data_path()
    EspeakWrapper.set_library(espeakng_loader.get_library_path())
    espeak = EspeakBackend("cs", with_stress=False)

    # espeak a akustický model zapisují některé fonémy jinak.
    nahrady = {"i": "ɪ", "e": "ɛ", "eː": "ɛː", "ts": "t͡s", "tʃ": "t͡ʃ", "dʒ": "d͡ʒ",
               "oʊ": "ou̯", "aʊ": "au̯", "eʊ": "eu̯", "eɪ": "ɛ j", "ŋ": "n",
               "r̝̊": "r̝", "r̩": "r", "l̩": "l", "h": "ɦ"}

    vygenerovane = {}
    for slovo in sorted(slovnik):
        if slovo in zname:
            continue
        hodnota = espeak.phonemize([slovo], separator=Separator(phone=" ", word="|", syllable=""),
                                   strip=True)[0].replace("|", " ")
        fonemy = " ".join(nahrady.get(p, p) for p in hodnota.split()).split()
        fonemy = [p + ("_S" if len(fonemy) == 1 else "_B" if i == 0 else "_E" if i == len(fonemy) - 1 else "_I")
                  for i, p in enumerate(fonemy)]
        zname[slovo].append(fonemy)
        vygenerovane[slovo] = fonemy

    (prace / "vygenerovane-vyslovnosti.json").write_text(
        json.dumps(vygenerovane, ensure_ascii=False, indent=2), encoding=UTF8)

    # ---- lexikon (L.fst) ----
    lex = [(w, 1 / len(zname[w]), p) for w in sorted(slovnik) for p in zname[w]] + [("[unk]", 1., ["SPN"])]
    pocty = collections.Counter(tuple(p) for _, _, p in lex)
    predpony = {tuple(p[:i]) for _, _, p in lex for i in range(1, len(p))}
    pouzite = collections.Counter()
    rozliseny = []
    max_rozlis = 0
    for slovo, pravdepodobnost, fonemy in lex:
        klic = tuple(fonemy)
        if pocty[klic] > 1 or klic in predpony:
            pouzite[klic] += 1
            max_rozlis = max(max_rozlis, pouzite[klic])
            fonemy = fonemy + ["#" + str(pouzite[klic])]
        rozliseny.append((slovo, pravdepodobnost, fonemy))

    fonemy_tab = kaldifst.SymbolTable.read_text(str(prace / "phones.txt"))
    for _, _, vyslovnost in lex:
        for f in vyslovnost:
            if fonemy_tab.find(f) < 0:
                raise ValueError("Neznámý foném akustického modelu: " + f)

    slova_tab = kaldifst.SymbolTable()
    slova_tab.add_symbol("<eps>", 0)
    for slovo in sorted(slovnik | {"[unk]"}):
        slova_tab.add_symbol(slovo)
    slova_tab.add_symbol("#0")
    slova_tab.write_text(str(prace / "words.txt"))

    for i in range(max_rozlis + 2):
        fonemy_tab.add_symbol("#" + str(i))
    (prace / "disambig.int").write_text(
        "\n".join(str(fonemy_tab.find("#" + str(i))) for i in range(max_rozlis + 2)), encoding=UTF8)

    modul_cesta = Path(kaldi_active_grammar.__file__).parent / "kaldi/make_lexicon_fst.py"
    spec = importlib.util.spec_from_file_location("make_lexicon", modul_cesta)
    modul = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(modul)
    text = io.StringIO()
    with contextlib.redirect_stdout(text):
        modul.write_fst_with_silence(rozliseny, .5, "SIL", "#" + str(max_rozlis + 1))
    lexikon = kaldifst.compile(text.getvalue(), isymbols=fonemy_tab, osymbols=slova_tab)
    kaldifst.add_self_loops(lexikon, [fonemy_tab.find("#0")], [slova_tab.find("#0")])
    kaldifst.arcsort(lexikon, "olabel")
    lexikon.write(str(prace / "L.fst"))

    # ---- gramatika (G.fst) ----
    #
    # VOLNÁ SMYČKA SLOV, ne vynucené věty. Neúplný povel („oranžový") musí
    # projít až k parseru, který ho podrží a slepí s dalším — kdyby gramatika
    # pouštěla jen celé věty, rozpadlá věta by se ztratila celá.
    vsechna = sorted(slovnik | {"[unk]"})
    stavy = {slovo: i + 1 for i, slovo in enumerate(vsechna)}

    napovedy = collections.defaultdict(set)
    for radek in (ZDE / "cs-napovedy.txt").read_text(encoding=UTF8).splitlines():
        fraze = radek.split("#")[0].split()
        for prvni, druhe in zip(fraze, fraze[1:]):
            if prvni not in slovnik or druhe not in slovnik:
                raise ValueError("Nápověda mimo slovník: %s %s" % (prvni, druhe))
            napovedy[prvni].add(druhe)

    oblouky = ["0 %d %s %s %.8f" % (stavy[w], w, w, math.log(len(vsechna))) for w in vsechna]
    for slovo, stav in stavy.items():
        dalsi = napovedy[slovo]
        # Návrat do výchozího stavu drží každé slovo dostupné po každém jiném.
        oblouky.append("%d 0 #0 <eps> %.8f" % (stav, -math.log(.35) if dalsi else 0))
        for nasledujici in sorted(dalsi):
            cena = -math.log(.65 / len(dalsi) + .35 / len(vsechna))
            oblouky.append("%d %d %s %s %.8f" % (stav, stavy[nasledujici], nasledujici, nasledujici, cena))
    gramatika = "\n".join(oblouky + [str(i) for i in range(len(vsechna) + 1)]) + "\n"
    graf = kaldifst.compile(gramatika, isymbols=slova_tab, osymbols=slova_tab)
    kaldifst.arcsort(graf, "ilabel")
    graf.write(str(prace / "G.fst"))

    config = dict(tree_rxfilename=str(prace / "tree"), model_rxfilename=str(zaklad / "am/final.mdl"),
                  lex_rxfilename=str(prace / "L.fst"), disambig_rxfilename=str(prace / "disambig.int"),
                  word_syms_filename=str(prace / "words.txt"), simplify_lg=False, verbose=0,
                  hclg_wxfilename=str(prace / "HCLG.fst"), nonterm_phones_offset=-1)
    (prace / "config.json").write_text(json.dumps(config), encoding=UTF8)
    subprocess.run([sys.executable, __file__, "--jen-kompilace", str(prace / "config.json")], check=True)

    for slozka in ["am", "conf", "ivector"]:
        shutil.copytree(zaklad / slozka, cil / slozka, dirs_exist_ok=True)
    (cil / "graph/phones").mkdir(parents=True, exist_ok=True)
    for soubor in ["HCLG.fst", "words.txt"]:
        shutil.copy(prace / soubor, cil / "graph" / soubor)
    shutil.copy(zaklad / "graph/phones/word_boundary.int", cil / "graph/phones/word_boundary.int")

    # JEN UNIXOVÉ KONCE ŘÁDKŮ. Na Windows píše kaldifst words.txt s CRLF.
    # Vosk pro PC to snese, starší Vosk v brýlích ne: „0\r" nepřečte jako
    # číslo a model odmítne („Could not read symbol table").
    slova = cil / "graph/words.txt"
    slova.write_bytes(slova.read_bytes().replace(b"\r\n", b"\n"))
    (cil / "README").write_text(
        "Graf povelů pro BP (hlas vs. menu v MR). Akustický model: "
        "vosk-model-small-cs-0.4-rhasspy (MIT).\n"
        "Postaveno nástrojem Tools/OfflineVoice/kompilovat_graf.py.\n", encoding=UTF8)

    print("Zkompilováno %d slov, %d výslovností doplněno přes espeak: %s"
          % (len(slovnik), len(vygenerovane), ", ".join(sorted(vygenerovane))))


if __name__ == "__main__":
    if sys.argv[1] == "--jen-kompilace":
        jen_kompilace(sys.argv[2])
    else:
        postav(*(Path(p).resolve() for p in sys.argv[1:4]))

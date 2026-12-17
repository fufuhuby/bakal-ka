#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
Zkouška zkompilovaného modelu bez mikrofonu: povely namluví espeak (česky)
a přepíše je Vosk se stejným modelem, jaký jede v brýlích.

CO TO OVĚŘÍ: že se model načte, že slovník slova pozná a že z běžných
povelů vyjde správný text. CO TO NEOVĚŘÍ: přesnost na lidském hlase —
espeak zní roboticky a čistě, skutečná řeč v místnosti je těžší.

Použití: python test_modelu.py SLOZKA_MODELU
"""
import ctypes
import json
import sys
import time

import espeakng_loader
import vosk

POVELY = [
    "modrá kostka",
    "červená krychle",
    "zelená koule",
    "žlutý jehlan",
    "fialový osmistěn",
    "oranžový válec",
    "růžový kužel",
    "modrý torus",
    "velká červená kostka",
    "malý modrý osmistěn",
    "střední zelený torus",
    "dej mi prosím modrou kostku",
    "zpět",
    "ukaž plán",
    "oranžový",
    "osmistěn",
]

VZORKOVANI = 16000


def namluvit(text):
    """Vrátí 16bit PCM mono 16 kHz namluvené espeakem."""
    lib = ctypes.cdll.LoadLibrary(espeakng_loader.get_library_path())
    vzorky = []

    CALLBACK = ctypes.CFUNCTYPE(ctypes.c_int, ctypes.POINTER(ctypes.c_short), ctypes.c_int, ctypes.c_void_p)

    def sber(wav, pocet, udalosti):
        if pocet > 0:
            vzorky.extend(wav[:pocet])
        return 0

    zpetne = CALLBACK(sber)
    # AUDIO_OUTPUT_SYNCHRONOUS = 2
    rate = lib.espeak_Initialize(2, 0, espeakng_loader.get_data_path().encode("utf-8"), 0)
    lib.espeak_SetSynthCallback(zpetne)
    lib.espeak_SetVoiceByName(b"cs")
    data = text.encode("utf-8")
    # espeakCHARS_UTF8 = 1
    lib.espeak_Synth(data, len(data) + 1, 0, 0, 0, 1, None, None)
    lib.espeak_Synchronize()

    # Převzorkování z rychlosti espeaku na 16 kHz (lineárně, stačí na test).
    if rate == VZORKOVANI:
        vystup = vzorky
    else:
        pomer = rate / VZORKOVANI
        n = int(len(vzorky) / pomer)
        vystup = []
        for i in range(n):
            x = i * pomer
            j = int(x)
            k = min(j + 1, len(vzorky) - 1)
            vystup.append(int(vzorky[j] + (vzorky[k] - vzorky[j]) * (x - j)))
    # ticho okolo, jako u skutečné promluvy
    ticho = [0] * int(0.25 * VZORKOVANI)
    return ticho + vystup + ticho


def main():
    vosk.SetLogLevel(-1)
    model = vosk.Model(sys.argv[1])

    trefa = 0
    for povel in POVELY:
        pcm = namluvit(povel)
        bajty = b"".join(int(v).to_bytes(2, "little", signed=True) for v in pcm)

        rec = vosk.KaldiRecognizer(model, VZORKOVANI)
        rec.SetWords(True)
        start = time.perf_counter()
        rec.AcceptWaveform(bajty)
        vysledek = json.loads(rec.FinalResult())
        ms = (time.perf_counter() - start) * 1000

        text = vysledek.get("text", "")
        jistota = min((w["conf"] for w in vysledek.get("result", [])), default=0)
        shoda = text == povel
        trefa += shoda
        print("%s  %-30s -> %-30s jistota %.2f  %4.0f ms"
              % ("✓" if shoda else "✗", povel, text, jistota, ms))

    print("\nshoda %d / %d" % (trefa, len(POVELY)))


if __name__ == "__main__":
    main()

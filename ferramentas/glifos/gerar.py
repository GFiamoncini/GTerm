#!/usr/bin/env python3
"""Gera app/Assets/Fontes/GTermGlifos.ttf: os ícones da Segoe Fluent Icons para fora do Windows.

A Segoe Fluent Icons só existe no Windows e a licença dela não deixa levá-la junto com o app. No
lugar, os mesmos desenhos da Fluent UI System Icons (MIT, da Microsoft, a família de onde a Segoe
saiu), cada um no código da Segoe que o Controls/Glifos.cs usa: com a GTerm Glifos depois da Segoe
na FontFamily, o Windows continua com a Segoe e o resto do app não muda.

Os ícones de 20 da Fluent têm 2 de folga em volta; a Segoe ocupa o quadrado inteiro. Por isso cada
desenho cresce 20/16 a partir do centro, e o quadrado fica entre a linha de base e a altura da letra
(ascendente = 1 em, descendente = 0): um TextBlock da GTerm Glifos tem a mesma altura que o da Segoe.

Uso (precisa do fontTools):
    python3 -m venv /tmp/fonttools && /tmp/fonttools/bin/pip install fonttools
    /tmp/fonttools/bin/python ferramentas/glifos/gerar.py

Glifo novo no Glifos.cs: acrescente o código e o nome da Fluent em GLIFOS (o nome está no
FluentSystemIcons-Regular.json do repositório deles) e gere de novo. O teste
GlifosDoLinuxCobremOsDoWindows avisa quando faltar algum.
"""
import json
import os
import sys
import urllib.request

from fontTools.fontBuilder import FontBuilder
from fontTools.pens.transformPen import TransformPen
from fontTools.pens.ttGlyphPen import TTGlyphPen
from fontTools.ttLib import TTFont

# a versão da Fluent UI System Icons de onde saem os desenhos
VERSAO = "a3de63245b4fa49c30e20d9838593a105affe774"
BASE = f"https://raw.githubusercontent.com/microsoft/fluentui-system-icons/{VERSAO}/fonts/"

# código da Segoe (o nome dela no comentário) -> ícone da Fluent
GLIFOS = {
    0xE70B: "note_20_regular",                  # QuickNote
    0xE70D: "chevron_down_20_regular",          # ChevronDown
    0xE70F: "edit_20_regular",                  # Edit
    0xE710: "add_20_regular",                   # Add
    0xE711: "dismiss_20_regular",               # Cancel
    0xE713: "settings_20_regular",              # Settings
    0xE721: "search_20_regular",                # Search
    0xE72C: "arrow_clockwise_20_regular",       # Refresh
    0xE734: "star_20_regular",                  # FavoriteStar
    0xE735: "star_20_filled",                   # FavoriteStarFill
    0xE738: "subtract_20_regular",              # Remove
    0xE73E: "checkmark_20_regular",             # CheckMark
    0xE73F: "arrow_minimize_20_regular",        # BackToWindow
    0xE74A: "arrow_up_20_regular",              # Up
    0xE74B: "arrow_down_20_regular",            # Down
    0xE74D: "delete_20_regular",                # Delete
    0xE74E: "save_20_regular",                  # Save
    0xE756: "window_console_20_regular",        # CommandPrompt
    0xE768: "play_20_regular",                  # Play
    0xE76C: "chevron_right_20_regular",         # ChevronRight
    0xE7E8: "power_20_regular",                 # PowerButton
    0xE823: "clock_20_regular",                 # Recent
    0xE890: "eye_20_regular",                   # View
    0xE894: "dismiss_20_regular",               # Clear
    0xE896: "arrow_download_20_regular",        # Download
    0xE8A5: "document_20_regular",              # Document
    0xE8AB: "arrow_swap_20_regular",            # Switch
    0xE8B7: "folder_20_regular",                # Folder
    0xE8BD: "chat_20_regular",                  # Message
    0xE8DE: "folder_arrow_right_20_regular",    # MoveToFolder
    0xE8F4: "folder_add_20_regular",            # NewFolder
    0xE8FD: "text_bullet_list_ltr_20_regular",  # BulletedList
    0xE90C: "panel_left_20_regular",            # DockLeft
    0xE90D: "panel_right_20_regular",           # DockRight
    0xE90E: "panel_bottom_20_regular",          # DockBottom
    0xE90F: "wrench_20_regular",                # Repair
    0xE943: "braces_20_regular",                # Code
    0xE946: "info_20_regular",                  # Info
    0xE99A: "bot_20_regular",                   # Robot
    0xE9D2: "data_area_20_regular",             # AreaChart
    0xEA8F: "alert_20_regular",                 # Ringer
    0xED1A: "eye_off_20_regular",               # Hide
}

EM = 2048
FAMILIA = "GTerm Glifos"


def baixar(pasta, nome):
    caminho = os.path.join(pasta, nome)
    if not os.path.exists(caminho):
        urllib.request.urlretrieve(BASE + nome, caminho)
    return caminho


def main():
    raiz = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
    cache = os.path.join(os.environ.get("XDG_CACHE_HOME", os.path.expanduser("~/.cache")), "gterm-glifos", VERSAO)
    os.makedirs(cache, exist_ok=True)

    fontes = {}
    for estilo in ("Regular", "Filled"):
        fonte = TTFont(baixar(cache, f"FluentSystemIcons-{estilo}.ttf"))
        with open(baixar(cache, f"FluentSystemIcons-{estilo}.json"), encoding="utf-8") as f:
            codigos = json.load(f)
        fontes[estilo.lower()] = (fonte, codigos, fonte.getBestCmap(), fonte.getGlyphSet())

    ordem = [".notdef"]
    desenhos = {".notdef": TTGlyphPen(None).glyph()}
    metricas = {".notdef": (EM, 0)}
    mapa = {}
    for codigo, nome in sorted(GLIFOS.items()):
        fonte, codigos, cmap, glifos = fontes["filled" if nome.endswith("_filled") else "regular"]
        origem = codigos.get("ic_fluent_" + nome)
        if origem is None or origem not in cmap:
            sys.exit(f"{nome} não existe na Fluent UI System Icons {VERSAO}")
        upm = fonte["head"].unitsPerEm
        # 20/16 a partir do centro, e do em da Fluent para o nosso
        k = EM / upm * 20 / 16
        meio = upm / 2
        caneta = TTGlyphPen(None)
        glifos[cmap[origem]].draw(TransformPen(caneta, (k, 0, 0, k, EM / 2 - meio * k, EM / 2 - meio * k)))
        glifo = f"uni{codigo:04X}"
        ordem.append(glifo)
        desenhos[glifo] = caneta.glyph()
        mapa[codigo] = glifo

    fb = FontBuilder(EM, isTTF=True)
    fb.setupGlyphOrder(ordem)
    fb.setupCharacterMap(mapa)
    fb.setupGlyf(desenhos)
    for glifo in ordem:
        g = desenhos[glifo]
        g.recalcBounds(fb.font["glyf"])
        metricas[glifo] = (EM, getattr(g, "xMin", 0))
    fb.setupHorizontalMetrics(metricas)
    fb.setupHorizontalHeader(ascent=EM, descent=0)
    fb.setupNameTable({
        "familyName": FAMILIA,
        "styleName": "Regular",
        "uniqueFontIdentifier": f"{FAMILIA} {VERSAO[:7]}",
        "fullName": FAMILIA,
        "psName": FAMILIA.replace(" ", ""),
        "version": "Version 1.000",
        "copyright": "Copyright (c) 2020 Microsoft Corporation",
        "licenseDescription": "MIT License. Desenhos da Fluent UI System Icons "
                              "(github.com/microsoft/fluentui-system-icons) nos códigos da Segoe Fluent Icons.",
        "licenseInfoURL": "https://github.com/microsoft/fluentui-system-icons/blob/main/LICENSE",
    })
    fb.setupOS2(version=4, sTypoAscender=EM, sTypoDescender=0, sTypoLineGap=0,
                usWinAscent=EM, usWinDescent=0, fsSelection=0x40 | 0x80)
    fb.setupPost()

    saida = os.path.join(raiz, "app", "Assets", "Fontes", "GTermGlifos.ttf")
    os.makedirs(os.path.dirname(saida), exist_ok=True)
    fb.save(saida)
    print(f"{saida}: {len(mapa)} glifos")


if __name__ == "__main__":
    main()

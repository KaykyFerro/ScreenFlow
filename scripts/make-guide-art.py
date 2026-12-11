#!/usr/bin/env python3
"""Gera as ilustrações originais do assistente de rede privada (SVG). Rode e depois converta para PNG (veja make-guide-art.md).
Elas são ilustrações genéricas: não são capturas de tela de nenhum modem."""
import pathlib, html

OUT = pathlib.Path(__file__).resolve().parent.parent / "src/ScreenFlow.App/Assets/Guides"
BG, PANEL, LINE, TEXT, MUTED, MINT, WARN, OK = "#12171c", "#1b232b", "#33414d", "#e8eef2", "#93a3b0", "#16a6a0", "#e5534b", "#3fb950"
W, H = 800, 360

def t(x, y, s, size=18, fill=TEXT, anchor="middle", weight="400"):
    return f'<text x="{x}" y="{y}" font-size="{size}" fill="{fill}" text-anchor="{anchor}" font-weight="{weight}" font-family="Segoe UI, Arial, sans-serif">{html.escape(s)}</text>'

def box(x, y, w, h, label="", fill=PANEL, stroke=LINE, size=16, sw=2, rx=10):
    s = f'<rect x="{x}" y="{y}" width="{w}" height="{h}" rx="{rx}" fill="{fill}" stroke="{stroke}" stroke-width="{sw}"/>'
    return s + (t(x + w / 2, y + h / 2 + size / 3, label, size) if label else "")

def arrow(x1, y1, x2, y2, color=MINT, dash=False):
    d = ' stroke-dasharray="8 6"' if dash else ""
    return (f'<line x1="{x1}" y1="{y1}" x2="{x2}" y2="{y2}" stroke="{color}" stroke-width="3"{d} marker-end="url(#a{color[1:]})"/>')

def pc(x, y, label, color=MINT):
    return (box(x, y, 110, 70, "", PANEL, color) + box(x + 35, y + 78, 40, 8, "", color, color, rx=3) + t(x + 55, y + 120, label, 15, MUTED))

def modem(x, y, label):
    return (box(x, y, 120, 54, "", PANEL, MINT) + ''.join(f'<circle cx="{x+20+i*22}" cy="{y+27}" r="5" fill="{MINT}"/>' for i in range(4)) + t(x + 60, y + 90, label, 15, MUTED))

def cloud(x, y, label):
    return (f'<ellipse cx="{x}" cy="{y}" rx="80" ry="38" fill="{PANEL}" stroke="{LINE}" stroke-width="2"/>' + t(x, y + 6, label, 17))

def mark_x(x, y):
    return f'<circle cx="{x}" cy="{y}" r="18" fill="{WARN}"/>' + f'<path d="M{x-8} {y-8} L{x+8} {y+8} M{x+8} {y-8} L{x-8} {y+8}" stroke="white" stroke-width="4"/>'

def mark_ok(x, y):
    return f'<circle cx="{x}" cy="{y}" r="18" fill="{OK}"/>' + f'<path d="M{x-9} {y} L{x-2} {y+8} L{x+10} {y-8}" stroke="white" stroke-width="4" fill="none"/>'

def field(x, y, w, label, value, hot=False):
    return (t(x, y - 8, label, 14, MUTED, "start") + box(x, y, w, 34, "", BG, MINT if hot else LINE, sw=3 if hot else 2, rx=6) + t(x + 12, y + 23, value, 16, MINT if hot else TEXT, "start"))

def svg(name, title, body):
    markers = ''.join(f'<marker id="a{c[1:]}" markerUnits="userSpaceOnUse" markerWidth="14" markerHeight="14" refX="12" refY="7" orient="auto"><path d="M0 0 L14 7 L0 14 z" fill="{c}"/></marker>' for c in (MINT, WARN, OK, MUTED))
    content = (f'<svg xmlns="http://www.w3.org/2000/svg" width="{W}" height="{H}" viewBox="0 0 {W} {H}" role="img" aria-label="{html.escape(title)}">'
               f'<defs>{markers}</defs><rect width="{W}" height="{H}" rx="14" fill="{BG}"/>'
               + t(24, 36, title, 20, TEXT, "start", "600") + t(W - 20, H - 14, "Ilustração genérica — não é uma captura do seu modem", 12, MUTED, "end") + body + '</svg>')
    (OUT / f"{name}.svg").write_text(content, encoding="utf-8")

# 1 topologia
svg("topologia", "Como a conexão direta funciona",
    pc(60, 130, "Seu PC (host)") + modem(250, 150, "Seu modem") + cloud(520, 175, "Internet") + pc(640, 130, "PC do amigo", MUTED)
    + arrow(170, 175, 245, 177) + arrow(375, 177, 440, 177) + arrow(600, 175, 640, 170, MUTED)
    + t(400, 290, "Só o tráfego do ScreenFlow passa por aqui — o resto da internet continua pelo modem de cada um.", 15, MUTED))

# 2 wan
svg("wan", "Confira o endereço WAN do modem",
    modem(60, 110, "Página de estado do modem") + field(260, 120, 230, "IPv4 de WAN (anote)", "ex.: 100.64.12.9", True)
    + box(260, 190, 480, 110, "", PANEL, LINE)
    + t(280, 220, "NÃO são públicos (sem conexão direta):", 15, WARN, "start", "600") + t(280, 246, "10.x.x.x  ·  172.16–31.x.x  ·  192.168.x.x  ·  100.64–127.x.x", 15, TEXT, "start")
    + t(280, 278, "Público = o mesmo endereço que o ScreenFlow mostra como visto de fora.", 15, OK, "start"))

# 3 cgnat
svg("cgnat", "CGNAT: o bloqueio está na operadora",
    pc(30, 130, "Seu PC") + modem(190, 150, "Seu modem") + box(360, 140, 140, 74, "NAT da operadora", PANEL, WARN, 15) + cloud(650, 175, "Internet")
    + arrow(145, 175, 185, 177) + arrow(315, 177, 355, 177) + arrow(505, 177, 565, 177, WARN, True)
    + mark_x(250, 110) + t(250, 80, "Abrir porta aqui não adianta", 15, WARN) + t(400, 310, "Peça à operadora um IPv4 público ou a ativação do IPv6.", 16, OK))

# 4 upnp
svg("upnp", "Mapeamento automático (UPnP), opcional",
    pc(60, 120, "ScreenFlow") + modem(330, 140, "Modem com UPnP ligado")
    + arrow(175, 160, 325, 160) + t(250, 148, "“abra só a porta UDP”", 14, MUTED) + arrow(325, 185, 175, 185, OK) + t(250, 208, "confirmado", 14, OK)
    + box(560, 140, 190, 90, "", PANEL, LINE) + t(580, 172, "UPnP", 16, TEXT, "start", "600") + '<rect x="660" y="156" width="64" height="26" rx="13" fill="#16a6a0"/><circle cx="711" cy="169" r="10" fill="white"/>'
    + t(580, 205, "Você decide se liga.", 13, MUTED, "start"))

# 5 reserva
svg("reserva", "Reserve o IP do computador (reserva DHCP)",
    box(40, 90, 720, 190, "", PANEL, LINE) + t(60, 122, "Reserva de endereço (nome varia conforme o modem)", 14, MUTED, "start")
    + field(60, 160, 200, "Nome", "Meu PC") + field(290, 160, 200, "MAC do computador", "AA:BB:CC:DD:EE:FF", True) + field(520, 160, 200, "IP reservado", "192.168.1.50", True)
    + box(60, 225, 120, 36, "Salvar", MINT, MINT, 15) + t(300, 248, "O ScreenFlow mostra o seu MAC e IP reais, para copiar.", 14, MUTED, "start"))

# 6 encaminhar
svg("encaminhar", "Encaminhamento de porta (só com IPv4 público)",
    box(40, 70, 720, 240, "", PANEL, LINE) + t(60, 102, "Port Forwarding / Virtual Server / NAT (o nome varia)", 14, MUTED, "start")
    + field(60, 140, 160, "Protocolo", "UDP", True) + field(250, 140, 160, "Porta externa", "porta do app", True) + field(440, 140, 160, "Porta interna", "porta do app", True) + field(60, 215, 240, "IP interno", "IP do computador host", True)
    + box(330, 215, 110, 34, "Salvar", MINT, MINT, 15) + t(60, 285, "Sem DMZ. Sem administração remota. Uma única porta UDP.", 14, WARN, "start"))

# 7 firewall
svg("firewall", "Firewall do Windows: só este programa, só esta porta",
    pc(60, 120, "Este PC") + f'<path d="M420 100 L520 125 L520 195 Q520 235 420 265 Q320 235 320 195 L320 125 Z" fill="{PANEL}" stroke="{MINT}" stroke-width="3"/>'
    + t(420, 175, "ScreenFlow.exe", 15) + t(420, 200, "porta UDP do app", 15, MINT, "middle", "600")
    + arrow(175, 160, 315, 170) + arrow(530, 170, 600, 165, OK) + t(700, 170, "Entrada permitida", 14, OK) + t(420, 300, "Não desligue o firewall.", 15, WARN))

# 8 ipv6
svg("ipv6", "IPv6: libere só o necessário",
    pc(40, 120, "PC com IPv6 global") + box(280, 130, 190, 90, "", PANEL, MINT) + t(375, 168, "Firewall do modem", 15) + t(375, 194, "permitir a porta UDP", 14, MINT)
    + cloud(640, 175, "Internet") + arrow(155, 165, 275, 175) + arrow(475, 175, 555, 175, OK)
    + t(400, 290, "Em IPv6 normalmente não há NAT: o que bloqueia é o firewall.", 15, MUTED))

# 9 testar
svg("testar", "Testar novamente",
    box(60, 90, 300, 180, "", PANEL, LINE) + ''.join(box(80, 112 + i * 44, 22, 22, "", BG, LINE, rx=4) + t(116, 129 + i * 44, s, 15, TEXT, "start") for i, s in enumerate(["Alterei o modem", "Alterei o Firewall", "Salvei as regras"]))
    + box(430, 130, 260, 56, "Testar novamente", MINT, MINT, 20) + arrow(560, 192, 560, 235) + mark_ok(560, 262) + t(600, 268, "só conta se o host for alcançável", 14, MUTED, "start"))

print("ok", sorted(p.name for p in OUT.glob("*.svg")))

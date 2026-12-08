# 1.7.8 — degradê e neon em todos os temas

Só estilo, sem mudar layout nem fluxos.

- Fundo da janela: `WindowGradient` (degradê de 3 pontos tingido pela cor do tema).
- Cartões e painéis laterais translúcidos (`CardGlass`, `CardGlassRaised`, `PanelGlass`) com borda em degradê suave (`CardEdge`).
- Botão ativo do menu: contorno `NeonBorder` (degradê da cor do tema) com brilho; sliders e barras de progresso com brilho.
- O brilho usa `AccentColor`, que o `ThemeManager` atualiza a cada tema. Os 10 temas e os modos escuro/claro saem de `ColorThemes.Palette`.
- Desempenho: sombras só em elementos pequenos e estáticos (item do menu, polegar do slider, barra de progresso), nunca sobre o vídeo.

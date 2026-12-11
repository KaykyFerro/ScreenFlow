# ScreenFlow 1.8.4

Correções do que apareceu ao testar a 1.8.3. Nada aqui foi testado num PC Windows de verdade: o que existe é teste automático
(Linux e CI do Windows) e leitura do código.

- **Degradê:** `SmoothGradient` troca o degradê de 3 pontos do fundo por um de muitos pontos (curva "smootherstep"), o que tira as
  faixas visíveis; um brilho suave (duas luzes radiais) entra por cima, e o painel do chat e a lista de servidores ficam
  translúcidos para o fundo aparecer. Vale para os dois modos e para os 10 temas de cor.
- **"+" do chat:** abre um menu (imagem, arquivo, áudio, criar enquete). "Criar enquete" abre uma janela com todas as ações
  (silenciar, ensurdecer, modo lento, proibir o chat, expulsar, passar o dono, dar cargo, renomear o servidor, travar e limpar
  canal), a pessoa/canal/cargo/nome/prazo, e mostra na hora o motivo quando a combinação não dá. Fora de um servidor, sem dono ou
  sem permissão, o menu explica o motivo. Enquete nova de outra pessoa gera um aviso no sininho.
- **Nome do servidor:** `RoomServer.CanRename` (dono, quem tem "Gerenciar o servidor", ou qualquer um se o servidor ainda não tem
  dono). Com dono, o nome vai no perfil assinado do servidor e vale para todo mundo; quem não pode não vê "Mudar o nome…" e o
  campo fica travado em "Editar a rede e a conexão…".
- **Sala da rede:** sai da lista de servidores assim que existe um servidor de verdade; abre direto o último servidor usado.
- **Áudio no misturador:** além do nome, cada sessão (voz, avisos, transmissões) ganha ícone e grupo próprios
  (`SetGroupingParam`), e a sessão é achada também por ser nova no processo. **Limite:** programas que agrupam o som por processo
  (alguns misturadores de terceiros) continuam vendo um "ScreenFlow" só; separar por processo exigiria um processo auxiliar por
  saída, o que não foi feito.

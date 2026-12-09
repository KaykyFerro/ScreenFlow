# Relatório de otimização

## Mídia e rede

Medições feitas no Linux (.NET 10, Release, `GC.GetAllocatedBytesForCurrentThread` e simulações em código real, sem mocks).
O que depende de Windows, GPU ou rede de verdade está marcado como "não medido aqui".

### Aplicadas

| # | Mudança | Antes | Depois |
|---|---------|-------|--------|
| 1 | Remontagem de frames: pedaços em `ArrayPool`, lista de prontos reaproveitada (`FrameReassembler.Add(..., List)`) | 2.270 B alocados por pacote recebido; 359 ms para 192.000 pacotes | 1.105 B por pacote (o que sobra é o próprio frame entregue, ~1.040 B/pacote); 213 ms |
| 2 | Orçamento de retransmissão por viewer (`RetransmitBudget`, 25% do bitrate do stream, piso de 1 Mbps, 0,5 s de saldo) | NACK sem limite: um viewer pedindo 512 pacotes a cada 10 ms (stream de 20 Mbps) fazia o host oferecer 319,5 MB em 5 s | 3,4 MB aceitos em 5 s (5,5 Mbps, o teto de 25% mais o saldo inicial); o resto é descartado e contado |
| 3 | Teto de 4 MB na fila urgente do pacer (apaga as mais antigas) | Fila urgente sem teto | Limitada; teste cobre a ordem do que sobra |
| 4 | Controle adaptativo: recebido x enviado, RTT por viewer, histerese 5/10/20/60, jitter RFC 3550 | Ver as três simulações abaixo | Ver abaixo |
| 5 | Captura perdida: `CaptureRecoveryPolicy` e reaproveitamento do `GpuDevice` | Recriava captura e `GpuDevice` para sempre, com a imagem congelada nos viewers | Até 4 falhas (janela) ou 10 (monitor) com espera 1, 1, 2, 3, 5 s; depois avisa os viewers (ByeMessage) e a interface e para. Não medido aqui (WGC só existe no Windows) |
| 6 | Pacer sem exceção solta; Dispose espera a thread antes de descartar o evento | Uma exceção na thread do ritmo de envio derrubava o processo | Tratada por pacote, com log limitado |
| 7 | FrameReassembler: `Count` máximo de 4096, teto de 8 MiB por frame, ressincronização por salto de FrameId (> 1024) | `SkipToKeyframe` e `Tick` podiam iterar até 2^31 ids com o lock preso; `Count` 65.535 alocava o frame | Salto de 1e9 termina em menos de 200 ms (testado); `Count` 65.535 é recusado |
| 8 | Áudio: reabrir captura e saída com espera crescente (1, 2, 5, 10, 10, 10 s) e avisar ao desistir | Falha no `Restart` só logava e o som ficava mudo para sempre | Tentativas com backoff, `Log.Warn` com a causa, `Notice` para a interface. Não medido aqui (WASAPI) |
| 9 | IPv6 dual-mode no socket de mídia UDP | Só IPv4 | Socket IPv6 com `DualMode` quando o SO suporta; chave `SCREENFLOW_UDP_IPV4=1` volta a IPv4. Não validado em socket real aqui: este ambiente não tem IPv6 (`Socket.OSSupportsIPv6` é falso) |

#### Simulações do controle adaptativo (controle antigo copiado do commit anterior x novo, 1 amostra por segundo)

| Cenário | Antes | Depois |
|---------|-------|--------|
| Link de 12 Mbps com perfil de 20 Mbps, 600 s: mudanças de qualidade | 174 | 24 |
| Viewer longe (150 ms de RTT normal) entra aos 30 s, sem perda, 120 s: reduções de qualidade | 21 (bitrate final 3.651 kbps) | 0 (bitrate final 20.000 kbps) |
| Viewer recebe 70% do que o host enviou, sem perda nem excesso de RTT: primeira redução | nunca (60 s) | 1 s (2ª amostra) |

#### Evidências por teste

Testes novos, todos em `tests/ScreenFlow.Tests`: `CaptureRecoveryTests`, `RetransmitBudgetTests`, `AdaptiveNetworkTests`,
`FrameReassemblerLimitsTests`, `MediaEndpointsTests`, `RetryBackoffTests`. A medição de alocação do remontador roda como teste
(`Alocacao_por_pacote_fica_perto_do_proprio_frame_entregue`, limite de 1.300 B por pacote).

### Oportunidades (não aplicadas)

- **Entrega do frame remontado**: `AssembledFrame.Data` ainda aloca um `byte[]` por frame (~100 KB num frame de 100 KB, 1.040 B
  por pacote). Um buffer do pool devolvido pelo decoder eliminaria o resto da alocação por pacote, mas muda o contrato com
  `VideoDecoder`/fila de decodificação (precisa de dono claro do buffer).
- **Lado do host**: `Packetizer.Packetize` aloca ~207 B por pacote enviado (lista, `MediaChunk` por pacote e paridade). O
  `RetransmitCache` e o `Pacer.EnqueueFrame` (LINQ `Max`, lista de itens por frame) também alocam a cada frame.
- **Frame maior que 4096 pacotes**: `Packetizer.Split` ainda aceita até 65.535, mas o viewer agora recusa acima de 4096. Um
  keyframe 4K de 150 Mbps cabe (~4.080 pacotes em 0,25 s de stream); se algum encoder produzir mais, vale reduzir o keyframe no
  host ou subir `Packetizer.MaximumReceivedPacketsPerFrame`.
- **Enviado por viewer**: o controle usa o total enviado dividido pelo número de viewers. Contar bytes por viewer deixaria a
  comparação recebido x enviado exata quando há servidor e viewers diretos misturados.
- **Câmera**: `CameraLoop` ainda recria `GpuDevice` a cada falha (fora do escopo do item 1).
- **IPv6 no resto do app**: sala UDP 47802, descoberta (broadcast IPv4) e listeners TCP (controle) continuam só em IPv4. Próximo
  passo: listeners TCP dual-mode e anúncio de endereço IPv6 na descoberta.
- **Jitter via vídeo**: sem áudio, o jitter usa o primeiro pacote de cada frame, que sofre o ritmo de envio do host (keyframes
  atrasam os frames seguintes). Marcar no host o instante real de saída do pacote no cabeçalho daria uma medida mais limpa.

### Só se valida em Windows ou hardware real

- Captura WGC: `Item.Closed` de janela e de monitor, `Dispose` com callback em voo, `ReleaseFrame` do DXGI e o aviso aos viewers
  (`HostSession.CaptureLost`, `ByeMessage` com código `ended` sem retorno).
- Áudio: `Restart` com dispositivo que demora a voltar (Bluetooth), mensagem de desistência na interface.
- IPv6 dual-mode: `DualMode` com bind em endereço IPv4 mapeado (adaptador da Radmin), relay e viewer em IPv4 e IPv6.
- Controle adaptativo contra rede real (Wi-Fi com fila cheia, Radmin): os limiares (0,85, 30 ms de jitter, 30 s e 60 s) vêm do
  pedido e precisam de calibração em campo.

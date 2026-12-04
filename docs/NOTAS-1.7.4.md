# ScreenFlow 1.7.4

Otimização dos pontos críticos, sem mudar o que o app faz.

## O que mudou
- **Coletor de lixo (GC) ajustado para vídeo**: um frame 4K codificado passa de 85 KB e caía no "heap de objetos grandes" do .NET, onde cada frame disparava uma coleta completa (gen2). Agora o limite é 1 MB (`System.GC.LOHThreshold`) e o app mantém a memória já reservada (`RetainVM`). Está em `src/ScreenFlow.App/runtimeconfig.template.json`.
- **Remontagem de frames (quem assiste)**: a recuperação por FEC não aloca mais uma lista por grupo a cada pacote que chega, e para de contar assim que vê mais de um pacote faltando.
- **Montagem do FEC (quem transmite)**: a paridade percorre o grupo sem alocar listas.
- **Cache de retransmissão**: sem LINQ a cada frame.

## Medições (Linux, sintético, 9 000 frames de 120 KB, 3 % de perda)
| | antes | depois |
|---|---|---|
| Coletas gen2 | 181 | 1 |
| Pausa total do GC | 220 ms | 38 ms |
| Memória alocada na remontagem | 816 MB | 663 MB (-19 %) |

O ganho do ajuste do GC foi medido com `DOTNET_GCLOHThreshold` (o mesmo valor do runtimeconfig). Captura, encoder, GPU e rede real não podem ser medidos fora de um Windows com placa de vídeo: faltam testes em PCs reais (FPS, uso de CPU/GPU e picos de atraso com 4K).

## Não alterado de propósito
- A lista de mensagens do chat (300 por canal) não usa virtualização: mudar isso mexe na rolagem e só dá para validar com o app aberto.

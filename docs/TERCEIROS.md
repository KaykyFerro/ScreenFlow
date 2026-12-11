# Componentes de terceiros (1.7.0)

| Componente | Para que serve | Licença |
| --- | --- | --- |
| RNNoise (Xiph.Org), pelo pacote NuGet `YellowDogMan.RRNoise.NET` 0.1.9 | Cancelamento de ruído do microfone (só o `rnnoise.dll` é usado) | BSD-3-Clause (RNNoise), MIT (pacote) |
| ONNX Runtime (`Microsoft.ML.OnnxRuntime` 1.29.0) | Roda o modelo de recorte de pessoa na CPU | MIT |
| MediaPipe Selfie Segmentation, versão ONNX de `onnx-community/mediapipe_selfie_segmentation` (`Capture/Models/selfie_segmentation.onnx`, SHA-256 `3241ac4ad8aa35bdaf33946776db29f7c283a413aa0b0dacb9483594b4531aad`) | Separa a pessoa do fundo da câmera | Apache-2.0 (Google) |

Nada disto envia dados para fora do PC: o recorte e o filtro de ruído rodam localmente.

**Wintun** (WireGuard LLC), adaptador virtual da rede privada: **planejado, ainda não incluído** no instalador nem no repositório.
Quando entrar, a DLL será baixada no CI com conferência da assinatura Authenticode e de um hash de fonte primária, e esta
página passa a trazer a licença e a versão. A rede privada não usa nenhum código do WireGuard: o protocolo é próprio
([REDE-PRIVADA.md](REDE-PRIVADA.md)).

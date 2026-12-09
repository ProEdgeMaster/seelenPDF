# Recomendações OCR – Seelen.PrintSupport

## 1. Aspeto real do tipo de letra

O OCR reconhece caracteres, não fontes. O aspeto original vem da imagem; o texto fica invisível por baixo.

### Modelo "sandwich PDF"
- **Camada 1:** imagem original da página, sem alterações.
- **Camada 2:** texto OCR invisível (render mode 3, `3 Tr`), posicionado por palavra com as bounding boxes do OCR.

### Boas práticas
- Ajustar a escala horizontal (`Tz`) ou o espaçamento para a largura do texto invisível igualar a da palavra na imagem.
- Embeber uma fonte invisível mínima com `ToUnicode` (obrigatório em PDF/A), por exemplo a GlyphLessFont do Tesseract.
- Corrigir deskew e usar a orientação/baseline da linha, não apenas o retângulo.
- Não substituir a imagem por texto renderizado (altera o aspeto). Só em reconstrução total ("editable output"), com fontes equivalentes e fidelidade aproximada.
- Usar compressão MRC (fundo, texto, máscara) para texto nítido com ficheiros pequenos.

## 2. Práticas de elite para fiabilidade e leitura

### Pré-processamento (maior impacto)
- 300 dpi para texto normal; 400–600 dpi para texto pequeno.
- Deskew, despeckle, remoção de bordas e ruído.
- Normalização de contraste e iluminação.
- Binarização adaptativa (Sauvola ou Otsu local).
- Deteção e correção de orientação (0/90/180/270).
- **Usar a imagem original no PDF final**; o pré-processamento serve apenas o OCR.

### Motor e modelos
- Modelos neurais (LSTM/transformer).
- Idioma correto (`pt-PT` vs `pt-BR`).
- Ensemble de vários motores com votação, para documentos críticos.
- Análise de layout antes do OCR: colunas, tabelas, cabeçalhos, rodapés, ordem de leitura.

### Fiabilidade e qualidade
- Guardar confiança por palavra e por página.
- Limiar mínimo; abaixo dele, revisão humana (human-in-the-loop).
- Pós-processamento com dicionário/modelo de linguagem e validadores (NIF, IBAN, datas, MRZ).
- Medir CER/WER num conjunto de teste representativo.
- Registar versão do motor e modelo nos metadados, para auditoria.

### Arquivo e conformidade
- PDF/A-2b ou 3b com texto pesquisável.
- Preservar o original; OCR como derivado.
- OCR local (on-premise) para dados sensíveis, alinhado com `PRIVACY.md`.

## 3. Aplicação ao projeto

`Windows.Media.Ocr` é rápido, local e compatível com AOT, mas:
- não fornece confiança por palavra;
- tem análise de layout limitada;
- perde precisão em texto degradado.

### Ações recomendadas
1. Manter a imagem original como base e injetar texto invisível por palavra (`OcrWord.BoundingRect`).
2. Pré-processar apenas a cópia enviada ao OCR.
3. Embeber fonte invisível com `ToUnicode` para o Ghostscript/PDF/A não rejeitar.
4. Avaliar Tesseract 5 (LSTM, saída TSV/hOCR com confiança) como motor alternativo ou complementar.
5. Criar um conjunto de teste e métricas CER/WER para validar regressões.
6. Gravar versão do motor e idioma nos metadados XMP.

## 4. Tesseract 5 (LSTM, hOCR/TSV)

Motor OCR open source (Apache 2.0). A versão 5 usa por defeito o motor **LSTM**; o motor clássico existe só como opção legada.

### LSTM
- Lê a **linha de texto inteira** como sequência, em vez de segmentar caracteres isolados. Resulta melhor em texto degradado, com ligaturas ou fontes variadas.
- Modelos em ficheiros `.traineddata`, em três variantes:
  - `tessdata_fast`: mais rápido, menos preciso.
  - `tessdata`: equilibrado.
  - `tessdata_best`: mais preciso e mais lento. Recomendado para arquivo.
- Português: `por`. Combinação de idiomas: `por+eng`.
- `--oem 1` seleciona apenas LSTM.
- `--psm` define a segmentação de página: `3` automática, `4` uma coluna, `6` bloco uniforme.

### Formatos de saída com confiança

**TSV** (uma linha por elemento):

```
level page_num block_num par_num line_num word_num left top width height conf text
5     1        1         1       1        1        120  80  240   32     96.4 Fatura
```

- `level`: 1 página, 2 bloco, 3 parágrafo, 4 linha, 5 palavra.
- `left`, `top`, `width`, `height`: bounding box em pixéis.
- `conf`: confiança de 0 a 100; `-1` nos níveis que não são palavras.
- Fácil de ler em C#; ideal para calcular a confiança média por página.

**hOCR** (HTML com microformato):

```html
<span class='ocr_line' title='bbox 120 80 900 112; baseline 0.002 -6'>
  <span class='ocrx_word' title='bbox 120 80 360 112; x_wconf 96'>Fatura</span>
</span>
```

- Traz a mesma informação do TSV e acrescenta a **baseline** e o ângulo da linha.
- Permite posicionar o texto invisível com mais exatidão em linhas inclinadas.
- É mais verboso e exige um parser XML/HTML.

Outros formatos disponíveis: `pdf` (sandwich PDF nativo), `txt`, `alto`.

### Fluxo de integração
1. Pré-processar a imagem (deskew, binarização) apenas para o OCR.
2. Executar `tesseract pagina.png saida -l por --oem 1 --psm 3 tsv`.
3. Ler o TSV e filtrar `level == 5` com `conf` válida.
4. Converter pixéis para pontos PDF: `pt = px * 72 / dpi`. Inverter o eixo Y (origem do PDF em baixo).
5. Escrever o texto invisível (`3 Tr`) por palavra, com fonte embebida e `ToUnicode`.
6. Usar `conf` para decidir o envio da página para revisão humana.

### Vantagens e limites

| Vantagens | Limites |
|---|---|
| Confiança por palavra | Mais lento que `Windows.Media.Ocr` |
| Modelos treináveis e afináveis | Sensível à qualidade da imagem |
| Muitos idiomas, incluindo `por` | Análise de layout e tabelas limitada |
| Corre local, sem enviar dados | Exige distribuir o executável e os `.traineddata` |

### Pontos de atenção no projeto
- O Tesseract é um executável nativo C++ e tem de ser empacotado no MSIX.
- A invocação por processo (`Process.Start`) é compatível com Native AOT.
  - Passar os argumentos de forma segura, sem concatenar strings do utilizador.
  - Propagar o `CancellationToken`.
- Assinar o executável (ver `deploy/Sign-EnterprisePackage.ps1`) e verificar as licenças de terceiros.
- Próximo passo sugerido: um `TesseractOcrService` com parser de TSV, a mesma interface do `WindowsPdfOcrService` e a conversão de coordenadas para PDF.

## 5. LSTM (Long Short-Term Memory)

Rede neuronal recorrente (RNN) criada em 1997 (Hochreiter e Schmidhuber) para processar **sequências**. Mantém contexto em sequências longas, onde uma RNN simples esquece o início (*vanishing gradient*).

### Funcionamento
Cada célula tem um **estado de memória** e três portas aprendidas:

| Porta | Função |
|---|---|
| Forget | Decide que parte da memória antiga se descarta |
| Input | Decide que informação nova se guarda |
| Output | Decide o que a célula devolve neste passo |

### Em OCR (Tesseract 5)
1. Uma parte convolucional extrai características de cada coluna de píxeis da linha.
2. A LSTM, normalmente **bidirecional**, usa o contexto antes e depois de cada posição.
3. Uma camada **CTC** converte a sequência em caracteres, sem segmentar letra a letra.

Distingue `l`, `1` e `I` pelo contexto e lida melhor com ligaturas e letras coladas.

### Limites
- Mais lenta que métodos clássicos (processa passo a passo).
- Modelos *transformer* (ex.: TrOCR) tendem a ser mais precisos, mas exigem mais recursos.
- Depende dos dados de treino: idiomas ou fontes pouco representados dão piores resultados.

## 6. PaddleOCR

Motor OCR open source (Apache 2.0) da Baidu, sobre o framework PaddlePaddle. Alternativa muito precisa ao Tesseract.

### Pipeline
1. **Deteção de texto** (DBNet): regiões como polígonos, mesmo inclinadas ou curvas.
2. **Classificação de orientação**: corrige linhas rodadas 180°.
3. **Reconhecimento** (CRNN/SVTR): lê o texto de cada região. PP-OCRv4/v5 usam modelos baseados em transformers.

Módulos opcionais: **PP-Structure** (layout, tabelas) e **PP-ChatOCR** (extração de campos com LLM).

### Vantagens
- Boa precisão em texto degradado, fotografias e layouts complexos.
- Deteção por polígonos, melhor em texto não alinhado.
- Modelos leves (mobile) e modelos "server" mais precisos.
- Mais de 80 idiomas, incluindo latino (português).
- Análise de layout e tabelas incluída.

### Limites
- Integração nativa em Python; em .NET exige wrappers (`PaddleOCRSharp`, `Sdcb.PaddleOCR`) ou exportação para ONNX.
- Dependências pesadas e MSIX maior.
- Confiança por linha, não por palavra (salvo configuração específica).
- Menos maduro para português europeu do que para chinês e inglês.

### Comparação

| Critério | Windows.Media.Ocr | Tesseract 5 | PaddleOCR |
|---|---|---|---|
| Texto limpo | Boa | Boa | Muito boa |
| Texto degradado/inclinado | Fraca | Média | Muito boa |
| Layout e tabelas | Não | Limitado | Sim (PP-Structure) |
| Confiança | Não | Por palavra | Por linha |
| Integração .NET/AOT | Nativa | Processo externo | ONNX Runtime |
| Tamanho | Zero | Médio | Maior |

## 7. ONNX e ONNX Runtime

**ONNX** (*Open Neural Network Exchange*) é um formato aberto para modelos de machine learning, independente do framework de treino. O ficheiro `.onnx` contém o grafo de operações, os pesos e a definição de entradas e saídas.

**ONNX Runtime** (ORT, Microsoft, MIT) executa esses modelos, otimizado para inferência.

- Multiplataforma (Windows, Linux, macOS, Android, iOS).
- *Execution providers*: CPU, **DirectML** (qualquer GPU no Windows), CUDA/TensorRT (NVIDIA), NPU em PCs Copilot+.
- Otimizações automáticas: fusão de operadores, quantização INT8.
- NuGet: `Microsoft.ML.OnnxRuntime` (ou `.DirectML`).

### Exemplo em C#

```csharp
using var session = new InferenceSession("modelo.onnx");
var input = new DenseTensor<float>(dados, new[] { 1, 3, 48, 320 });
var inputs = new[] { NamedOnnxValue.CreateFromTensor("x", input) };
using var results = session.Run(inputs);
var output = results.First().AsTensor<float>();
```

O pré-processamento (redimensionar, normalizar) e o pós-processamento (decodificar CTC, polígonos) são implementados em C#.

### Vantagens e limites
- (+) Sem Python, corre local, bom desempenho em CPU/GPU, modelos atualizáveis trocando o ficheiro.
- (−) Exportação nem sempre perfeita; é preciso reimplementar a lógica em redor do modelo; DLLs nativas e modelos aumentam o MSIX.

### Plano para PaddleOCR via ONNX no projeto
1. Obter os modelos PP-OCR em ONNX (deteção, orientação, reconhecimento).
2. Referenciar `Microsoft.ML.OnnxRuntime` (ou `.DirectML`).
3. Implementar em C# o pré-processamento, a deteção (DBNet) e o decodificador CTC.
4. Empacotar `.onnx` e DLLs nativas no MSIX e assiná-los.
5. Validar com CER/WER num conjunto de teste em português.
6. Manter `Windows.Media.Ocr` como predefinição e oferecer Tesseract ou PaddleOCR (ONNX) como motores opcionais para documentos difíceis, escolhidos pela confiança da primeira passagem.

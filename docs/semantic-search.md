# Semantic search (local RAG retrieval)

`tekla_search_api` and `tekla_search_attributes` search **local** Tekla knowledge — nothing is
sent anywhere:

| Corpus | Source | Documents |
|---|---|---|
| Open API | the reference generated from the installed Tekla DLLs + XML docs (`%LOCALAPPDATA%\TeklaMcp\api-reference`) | one per type and per constructor/property/method/field/enum value |
| Attributes | `contentattributes*.lst` of the install (`TplEd\settings`) and of `XS_SYSTEM`/`XS_FIRM`/`XS_PROJECT`; UDA definitions of the open environment (with their labels) | one per attribute / UDA |

## Modes

* **BM25 (always on).** Keyword ranking that splits identifiers (`GetReportProperty` →
  get, report, property) and ignores Polish diacritics.
* **Hybrid (opt-in).** With `TEKLA_MCP_SEMANTIC=1` and the embedding model installed, every
  document is embedded once with **multilingual-e5-small** (ONNX Runtime, in-process, CPU) and
  results are fused from the BM25 and the cosine ranking (reciprocal-rank fusion). Questions in
  Polish, English, Russian, … find English API docs.

The vectors are built in the background on the first search (a few minutes for the API corpus on
a laptop CPU); until then the tools answer with BM25 and say so in `semanticStatus`. Vectors are
cached in `%LOCALAPPDATA%\TeklaMcp\semantic` per corpus and model, so later starts are instant.

## Install the model (once)

The model is MIT-licensed and is **not shipped** with the server. Download two files from
`https://huggingface.co/Xenova/multilingual-e5-small`:

* `onnx/model_quantized.onnx` (≈118 MB)
* `tokenizer.json`

and put them in `%LOCALAPPDATA%\TeklaMcp\models\multilingual-e5-small\` (or any folder named by
`TEKLA_MCP_EMBEDDING_MODEL`). Then set in the MCP client's `env` block:

```json
"TEKLA_MCP_SEMANTIC": "1"
```

## Notes

* The tokenizer is a built-in SentencePiece-Unigram implementation reading `tokenizer.json`;
  normalization is NFKC (the model's precompiled charsmap is not reproduced byte-for-byte, which
  can change the segmentation of rare characters only).
* `TEKLA_MCP_ATTRIBUTE_FILES` adds attribute files or folders when auto-discovery misses them.
* Labels in `contentattributes*.lst` are label keys (`albl_Assembly_position`); they are shown
  humanized (“Assembly position”). UDA labels come from the environment as Tekla shows them.

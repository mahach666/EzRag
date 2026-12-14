# Languages

The web page speaks English, Russian, Spanish, Portuguese, French, German, Italian, Simplified Chinese (`zh-Hans`), Japanese and Korean. It starts in the language chosen in the selector at the top right, otherwise in the first language of the browser that EzRag has, otherwise in English (Traditional Chinese browsers get English).

## How it works

- The page is written in English and the English text is the key, as in NetIntelligentChat. Every other language is one file `src/EzRag.Server/wwwroot/lang/<code>.json` of `"English text": "translation"`; a text that is missing shows in English. `lang/languages.json` lists the languages with their own names.
- Text produced by the server itself (the labels `Drawing layers:` and `Image:` in the index, the messages of the REST API, the MCP tools) is English. Notes about a file and its progress are sent as codes and shown in the language of the page.
- **Language of descriptions** (Settings, vision model): by default a picture is described in the language of the document's own text (Cyrillic text means Russian; Chinese, Japanese and Korean are told apart too), otherwise the model follows the text in the picture and uses English when there is none; you can fix any of the ten languages instead.

## Add a language

Copy a file, translate the values, keep the `{placeholders}` and add the language to `languages.json`, to `VisionPrompts.LanguageNames` and to the list in `LocalizationTests`. The tests check that every table is complete, has no extra texts, keeps placeholders and technical names, and is written in its own script.

The tables were written by a model, not by native speakers; corrections are welcome.

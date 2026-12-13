from docshelf.config import SettingsStore


def test_env_overrides_lock_fields_and_decode_prefix_newlines(tmp_path, monkeypatch):
    monkeypatch.setenv("DOCSHELF_TOKEN", "operator-key")
    monkeypatch.setenv("DOCSHELF_EMBED_URL", "http://ollama:11434/v1")
    monkeypatch.setenv("DOCSHELF_EMBED_MODEL", "qwen3-embedding:0.6b")
    monkeypatch.setenv("DOCSHELF_EMBED_QUERY_PREFIX", "Instruct: find passages\\nQuery: ")
    store = SettingsStore(tmp_path / "settings.json")
    cur = store.current
    assert cur.access_key == "operator-key"
    assert cur.embeddings.enabled
    assert cur.embeddings.model == "qwen3-embedding:0.6b"
    assert cur.embeddings.query_prefix == "Instruct: find passages\nQuery: "
    locked = store.locked_fields()
    assert "embeddings.query_prefix" in locked
    assert "embeddings.base_url" in locked

    # An edit from the UI must not override a locked field, and the key never leaves in GET.
    store.update({"embeddings": {"model": "other", "document_prefix": "doc: "}})
    cur = store.current
    assert cur.embeddings.model == "qwen3-embedding:0.6b"
    assert cur.embeddings.document_prefix == "doc: "
    assert "operator-key" not in str(store.public_view())


def test_env_values_are_not_written_to_disk(tmp_path, monkeypatch):
    monkeypatch.setenv("DOCSHELF_EMBED_URL", "http://ollama:11434/v1")
    monkeypatch.setenv("DOCSHELF_EMBED_MODEL", "m")
    path = tmp_path / "settings.json"
    store = SettingsStore(path)
    store.update({"auto_index": True})
    text = path.read_text(encoding="utf-8")
    assert "ollama" not in text

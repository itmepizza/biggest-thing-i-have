#!/usr/bin/env python3
"""Minimal local LLM usage-logging proxy (Python 3 stdlib only).

Listens on 127.0.0.1:11435 by default and forwards HTTP requests to an
Ollama server on 127.0.0.1:11434. Token usage from Ollama-native
JSON/NDJSON and OpenAI-compatible JSON/SSE responses is appended as JSON
lines to %LOCALAPPDATA%\\LocalLlm\\usage.jsonl. Request bodies/prompts are
never logged.

Usage:
    python tools/ollama-usage-proxy.py
    python tools/ollama-usage-proxy.py --listen 11435 --upstream 127.0.0.1:11434
    python tools/ollama-usage-proxy.py --listen 0.0.0.0:11435 --log C:\\temp\\usage.jsonl

Environment overrides:
    OLLAMA_PROXY_LISTEN    (or OLLAMA_USAGE_PROXY_LISTEN / OLLAMA_PROXY_PORT)
    OLLAMA_PROXY_UPSTREAM  (or OLLAMA_USAGE_PROXY_UPSTREAM)
    OLLAMA_USAGE_LOG       (or LOCALLLM_USAGE_LOG)
"""
from __future__ import annotations

import argparse
import http.client
import json
import os
import sys
import threading
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlsplit

DEFAULT_LISTEN = "127.0.0.1:11435"
DEFAULT_UPSTREAM = "127.0.0.1:11434"
DEFAULT_LOG_DIR_PARTS = ("LocalLlm", "usage.jsonl")

HOP_BY_HOP = frozenset({
    "connection", "keep-alive", "proxy-authenticate", "proxy-authorization",
    "te", "trailer", "transfer-encoding", "upgrade", "proxy-connection",
})
NDJSON_TYPES = frozenset({
    "application/x-ndjson", "application/ndjson",
    "application/jsonl", "application/x-jsonlines",
})
OLLAMA_STREAM_PATHS = frozenset({"/api/chat", "/api/generate"})


def env_first(*names):
    for name in names:
        value = os.environ.get(name)
        if value:
            return value
    return None


def default_log_path():
    local = os.environ.get("LOCALAPPDATA")
    if not local:
        local = os.path.join(os.path.expanduser("~"), "AppData", "Local")
    return os.path.join(local, *DEFAULT_LOG_DIR_PARTS)


def parse_address(value, default_host, default_port):
    """Accept '1234', 'host:1234', or 'http://host:1234'."""
    raw = (value or "").strip()
    if not raw:
        return default_host, default_port
    if raw.isdigit():
        port = int(raw)
        if not 1 <= port <= 65535:
            raise ValueError("port out of range in %r" % value)
        return default_host, port
    if "://" not in raw:
        raw = "http://" + raw
    parts = urlsplit(raw)
    if parts.scheme != "http" or not parts.hostname:
        raise ValueError("expected [http://]host:port, got %r" % value)
    port = parts.port if parts.port is not None else default_port
    if not 1 <= port <= 65535:
        raise ValueError("port out of range in %r" % value)
    return parts.hostname, port


# --------------------------------------------------------------------------
# Usage extraction
# --------------------------------------------------------------------------

def _to_int(value):
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        return None
    try:
        return int(value)
    except (ValueError, OverflowError):
        return None


def _model_of(obj):
    model = obj.get("model")
    return model if isinstance(model, str) and model else None


def _openai_usage(usage, model):
    if not isinstance(usage, dict):
        return None
    if "prompt_tokens" not in usage and "completion_tokens" not in usage:
        return None
    inp = _to_int(usage.get("prompt_tokens")) or 0
    out = _to_int(usage.get("completion_tokens")) or 0
    if inp + out <= 0:
        return None
    result = {"model": model, "input_tokens": inp, "output_tokens": out}
    details = usage.get("prompt_tokens_details")
    if isinstance(details, dict) and "cached_tokens" in details:
        cached = _to_int(details.get("cached_tokens"))
        if cached is not None:
            result["cache_read_tokens"] = cached
    return result


def _ollama_usage(obj, fallback_model=None):
    if not isinstance(obj, dict):
        return None
    if "prompt_eval_count" not in obj and "eval_count" not in obj:
        return None
    inp = _to_int(obj.get("prompt_eval_count")) or 0
    out = _to_int(obj.get("eval_count")) or 0
    if inp + out <= 0:
        return None
    return {
        "model": _model_of(obj) or fallback_model,
        "input_tokens": inp,
        "output_tokens": out,
    }


def usage_from_json_object(obj):
    if not isinstance(obj, dict):
        return None
    model = _model_of(obj)
    found = _openai_usage(obj.get("usage"), model)
    if found:
        return found
    return _ollama_usage(obj, model)


def usage_from_json_bytes(body):
    try:
        obj = json.loads(body.decode("utf-8"))
    except Exception:
        return None
    return usage_from_json_object(obj)


class NdjsonUsageScanner:
    """Scans an Ollama NDJSON stream and keeps the last count-bearing object."""

    def __init__(self):
        self._buf = bytearray()
        self._usage = None
        self._model = None

    def feed(self, chunk):
        try:
            self._buf.extend(chunk)
            while True:
                idx = self._buf.find(b"\n")
                if idx < 0:
                    break
                line = bytes(self._buf[:idx])
                del self._buf[:idx + 1]
                self._on_line(line)
        except Exception:
            pass

    def _on_line(self, line):
        line = line.strip()
        if not line:
            return
        try:
            obj = json.loads(line.decode("utf-8", "replace"))
        except Exception:
            return
        if not isinstance(obj, dict):
            return
        model = _model_of(obj)
        if model:
            self._model = model
        found = _ollama_usage(obj, self._model)
        if found:
            self._usage = found

    def finish(self):
        try:
            if self._buf:
                line = bytes(self._buf)
                self._buf.clear()
                self._on_line(line)
        except Exception:
            pass
        return self._usage


class SseUsageScanner:
    """Scans OpenAI-style SSE 'data: {...}' lines for a usage object."""

    def __init__(self):
        self._buf = bytearray()
        self._usage = None
        self._model = None

    def feed(self, chunk):
        try:
            self._buf.extend(chunk)
            while True:
                idx = self._buf.find(b"\n")
                if idx < 0:
                    break
                line = bytes(self._buf[:idx])
                del self._buf[:idx + 1]
                self._on_line(line)
        except Exception:
            pass

    def _on_line(self, line):
        line = line.strip()
        if not line.startswith(b"data:"):
            return
        payload = line[5:].strip()
        if not payload or payload == b"[DONE]":
            return
        try:
            obj = json.loads(payload.decode("utf-8", "replace"))
        except Exception:
            return
        if not isinstance(obj, dict):
            return
        model = _model_of(obj)
        if model:
            self._model = model
        found = _openai_usage(obj.get("usage"), model or self._model)
        if found:
            self._usage = found

    def finish(self):
        try:
            if self._buf:
                line = bytes(self._buf)
                self._buf.clear()
                self._on_line(line)
        except Exception:
            pass
        return self._usage


def build_record(usage):
    record = {
        "timestamp": datetime.now(timezone.utc)
        .isoformat(timespec="milliseconds")
        .replace("+00:00", "Z"),
        "source": "Ollama",
        "model": usage.get("model") or "unknown",
        "input_tokens": int(usage.get("input_tokens") or 0),
        "output_tokens": int(usage.get("output_tokens") or 0),
    }
    if usage.get("cache_read_tokens") is not None:
        record["cache_read_tokens"] = int(usage["cache_read_tokens"])
    record["session_id"] = "proxy-%d" % os.getpid()
    return record


class UsageLogger:
    """Append-only, thread-safe JSONL writer. Never raises to the caller."""

    def __init__(self, path):
        self.path = path
        self._lock = threading.Lock()
        self._warned = False

    def log(self, usage):
        try:
            line = json.dumps(
                build_record(usage), ensure_ascii=False, separators=(",", ":")
            ) + "\n"
            data = line.encode("utf-8")
        except Exception:
            return
        try:
            with self._lock:
                parent = os.path.dirname(os.path.abspath(self.path))
                if parent:
                    os.makedirs(parent, exist_ok=True)
                with open(self.path, "ab") as fh:
                    fh.write(data)
                    fh.flush()
        except Exception as exc:
            if not self._warned:
                self._warned = True
                try:
                    print(
                        "ollama-usage-proxy: cannot write log %s: %s"
                        % (self.path, exc),
                        file=sys.stderr,
                    )
                except Exception:
                    pass


# --------------------------------------------------------------------------
# HTTP proxy
# --------------------------------------------------------------------------

def _hop_by_hop(headers):
    drop = set(HOP_BY_HOP)
    for key, value in headers:
        if key.lower() == "connection":
            for token in value.split(","):
                token = token.strip().lower()
                if token:
                    drop.add(token)
    return drop


def filter_headers(headers, extra_drop=()):
    drop = _hop_by_hop(headers)
    drop.update(extra_drop)
    return [(k, v) for k, v in headers if k.lower() not in drop]


class ProxyHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "OllamaUsageProxy/1.0"

    def log_message(self, fmt, *args):
        pass  # stay quiet; never log request details

    # ---- request side ----

    def _read_chunked_body(self):
        out = bytearray()
        while True:
            line = self.rfile.readline(65537)
            if not line:
                break
            size_text = line.split(b";", 1)[0].strip()
            try:
                size = int(size_text, 16)
            except ValueError:
                raise ValueError("invalid chunk size")
            if size == 0:
                while True:
                    trailer = self.rfile.readline(65537)
                    if trailer in (b"\r\n", b"\n", b""):
                        break
                break
            chunk = self.rfile.read(size)
            if not chunk:
                break
            out.extend(chunk)
            self.rfile.read(2)  # trailing CRLF
        return bytes(out)

    def _read_request_body(self):
        te = (self.headers.get("Transfer-Encoding") or "").lower()
        if "chunked" in te:
            return self._read_chunked_body()
        raw_len = self.headers.get("Content-Length")
        if raw_len is None:
            return None
        try:
            length = int(raw_len.strip())
        except ValueError:
            return None
        if length <= 0:
            return b""
        return self.rfile.read(length)

    def _upstream_target(self):
        raw = self.path or "/"
        if raw.startswith("http://") or raw.startswith("https://"):
            parts = urlsplit(raw)
            target = parts.path or "/"
            if parts.query:
                target += "?" + parts.query
            return target
        if not raw.startswith("/"):
            return "/" + raw
        return raw

    def _build_upstream_headers(self):
        drop = _hop_by_hop(self.headers.items())
        drop.update(("host", "content-length", "accept-encoding", "expect"))
        headers = {}
        for key, value in self.headers.items():
            if key.lower() in drop:
                continue
            headers[key] = value
        host = self.server.upstream_host
        if ":" in host and not host.startswith("["):
            host = "[%s]" % host
        if self.server.upstream_port != 80:
            host = "%s:%d" % (host, self.server.upstream_port)
        headers["Host"] = host
        headers["Connection"] = "close"
        return headers

    # ---- response side ----

    def _send_response_headers(self, status, reason, headers, extra=()):
        self.send_response_only(status, reason)
        for key, value in headers:
            self.send_header(key, value)
        for key, value in extra:
            self.send_header(key, value)
        self._headers_sent = True
        self.end_headers()

    def _send_plain(self, status, message):
        if self._headers_sent:
            return
        body = (message + "\n").encode("utf-8", "replace")
        try:
            self.send_response(status)
            self.send_header("Content-Type", "text/plain; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self._headers_sent = True
            self.end_headers()
            if self.command != "HEAD":
                self.wfile.write(body)
                self.wfile.flush()
        except OSError:
            self.close_connection = True

    def _log_usage(self, usage):
        logger = getattr(self.server, "usage_logger", None)
        if logger is not None and usage:
            try:
                logger.log(usage)
            except Exception:
                pass

    def _stream_response(self, status, reason, up_headers, resp, kind):
        scanner = SseUsageScanner() if kind == "sse" else NdjsonUsageScanner()
        headers = filter_headers(
            up_headers, extra_drop=("content-length", "transfer-encoding")
        )
        self._send_response_headers(
            status, reason, headers, extra=(("Transfer-Encoding", "chunked"),)
        )
        client_ok = True
        while True:
            chunk = resp.read1(65536)
            if not chunk:
                break
            scanner.feed(chunk)
            try:
                self.wfile.write(b"%X\r\n" % len(chunk) + chunk + b"\r\n")
                self.wfile.flush()
            except OSError:
                client_ok = False
                self.close_connection = True
                break
        usage = scanner.finish()
        if client_ok:
            try:
                self.wfile.write(b"0\r\n\r\n")
                self.wfile.flush()
            except OSError:
                self.close_connection = True
        self._log_usage(usage)

    def _relay_response(self, method, resp):
        status = resp.status
        reason = resp.reason or self.responses.get(status, "")
        up_headers = resp.getheaders()
        no_body = (
            method == "HEAD"
            or status in (204, 304)
            or 100 <= status < 200
        )

        if no_body:
            headers = filter_headers(up_headers)
            self._send_response_headers(status, reason, headers)
            return

        ctype = resp.getheader("Content-Type") or ""
        ct = ctype.split(";", 1)[0].strip().lower()
        path = urlsplit(self._upstream_target()).path.rstrip("/").lower() or "/"
        kind = None
        if ct == "text/event-stream":
            kind = "sse"
        elif ct in NDJSON_TYPES:
            kind = "ndjson"
        elif ct in ("", "application/octet-stream") and path in OLLAMA_STREAM_PATHS:
            kind = "ndjson"

        if kind:
            self._stream_response(status, reason, up_headers, resp, kind)
            return

        body = resp.read()
        usage = usage_from_json_bytes(body)
        if usage:
            self._log_usage(usage)
        headers = filter_headers(
            up_headers, extra_drop=("content-length", "transfer-encoding")
        )
        self._send_response_headers(
            status, reason, headers, extra=(("Content-Length", str(len(body))),)
        )
        if body:
            self.wfile.write(body)
            self.wfile.flush()

    # ---- entry point per request ----

    def _proxy(self, method):
        self._headers_sent = False
        conn = None
        try:
            body = self._read_request_body()
            up_headers = self._build_upstream_headers()
            conn = http.client.HTTPConnection(
                self.server.upstream_host, self.server.upstream_port, timeout=15
            )
            conn.request(method, self._upstream_target(), body=body, headers=up_headers)
            if conn.sock is not None:
                conn.sock.settimeout(None)  # allow long model generations
            resp = conn.getresponse()
            self._relay_response(method, resp)
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            self.close_connection = True
        except (OSError, http.client.HTTPException) as exc:
            if not self._headers_sent:
                self._send_plain(502, "Upstream error: %s" % exc)
            else:
                self.close_connection = True
        except Exception as exc:
            if not self._headers_sent:
                self._send_plain(500, "Proxy error: %s" % exc)
            else:
                self.close_connection = True
        finally:
            if conn is not None:
                try:
                    conn.close()
                except Exception:
                    pass


def _proxy_method(method):
    def handler(self):
        self._proxy(method)
    return handler


for _method in ("GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"):
    setattr(ProxyHandler, "do_" + _method, _proxy_method(_method))


class UsageProxyServer(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = os.name != "nt"

    def __init__(self, listen_address, upstream_host, upstream_port, usage_logger):
        self.upstream_host = upstream_host
        self.upstream_port = upstream_port
        self.usage_logger = usage_logger
        super().__init__(listen_address, ProxyHandler)


def main(argv=None):
    parser = argparse.ArgumentParser(
        description="Local Ollama/OpenAI usage-logging proxy.",
        epilog="Env: OLLAMA_PROXY_LISTEN, OLLAMA_PROXY_UPSTREAM, OLLAMA_USAGE_LOG",
    )
    parser.add_argument(
        "--listen",
        default=(
            env_first(
                "OLLAMA_PROXY_LISTEN", "OLLAMA_USAGE_PROXY_LISTEN",
                "OLLAMA_PROXY_PORT", "OLLAMA_USAGE_PROXY_PORT",
            )
            or DEFAULT_LISTEN
        ),
        help="listen address: port or host:port (default %s)" % DEFAULT_LISTEN,
    )
    parser.add_argument(
        "--upstream",
        default=(
            env_first("OLLAMA_PROXY_UPSTREAM", "OLLAMA_USAGE_PROXY_UPSTREAM")
            or DEFAULT_UPSTREAM
        ),
        help="upstream Ollama address: host:port or http://host:port (default %s)"
        % DEFAULT_UPSTREAM,
    )
    parser.add_argument(
        "--log",
        default=env_first("OLLAMA_USAGE_LOG", "LOCALLLM_USAGE_LOG") or default_log_path(),
        help="JSONL usage log path (default %%LOCALAPPDATA%%\\LocalLlm\\usage.jsonl)",
    )
    args = parser.parse_args(argv)

    try:
        listen_host, listen_port = parse_address(args.listen, "127.0.0.1", 11435)
        upstream_host, upstream_port = parse_address(args.upstream, "127.0.0.1", 11434)
    except ValueError as exc:
        parser.error(str(exc))
        return 2

    usage_logger = UsageLogger(args.log)
    try:
        server = UsageProxyServer(
            (listen_host, listen_port), upstream_host, upstream_port, usage_logger
        )
    except OSError as exc:
        print(
            "ollama-usage-proxy: cannot listen on %s:%d: %s"
            % (listen_host, listen_port, exc),
            file=sys.stderr,
        )
        return 1

    bound_host, bound_port = server.server_address[0], server.server_address[1]
    print(
        "ollama-usage-proxy: listening on http://%s:%d -> http://%s:%d (log: %s)"
        % (bound_host, bound_port, upstream_host, upstream_port, args.log),
        file=sys.stderr,
        flush=True,
    )
    try:
        server.serve_forever(poll_interval=0.5)
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()
    return 0


if __name__ == "__main__":
    sys.exit(main())

# SPDX-License-Identifier: AGPL-3.0-only
"""只获取锁定版本的官方依赖。缓存与每次下载均校验 SHA-256。"""

import hashlib
import json
import shutil
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from tempfile import NamedTemporaryFile
from urllib.parse import urlparse
from urllib.request import Request, urlopen

LOCK = Path(__file__).with_name("dependencies.json")
ORIGINS = {"registry.npmjs.org", "api.nuget.org", "huggingface.co"}


def digest(file: Path) -> str:
    """使用固定大小的缓冲区流式计算摘要，避免将大权重全部载入内存。"""
    check = hashlib.sha256()
    with file.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            check.update(chunk)
    return check.hexdigest()


def fetch(cache: Path, item: dict, offline: bool) -> Path:
    """仅接受锁文件中指定的 HTTPS 资源，临时文件校验通过后才进入缓存。"""
    dest = (cache / item["file"]).resolve()
    url = urlparse(item["url"])
    if not dest.is_relative_to(cache) or url.scheme != "https" or url.hostname not in ORIGINS:
        raise ValueError("Unexpected dependency: " + item["file"])
    if dest.is_file() and digest(dest) == item["sha256"]:
        return dest
    if offline:
        raise RuntimeError("Missing file or SHA-256 mismatch in offline mode: " + str(dest))
    dest.parent.mkdir(parents=True, exist_ok=True)
    print("Fetch", item["file"], flush=True)
    for attempt in range(3):
        tmp = None
        try:
            req = Request(item["url"], headers={"User-Agent": "Shishi-Formula-OCR-build/1.4"})
            with urlopen(req, timeout=120) as response:
                if urlparse(response.geturl()).scheme != "https":
                    raise ValueError("Insecure redirect")
                with NamedTemporaryFile(dir=dest.parent, delete=False) as stream:
                    tmp = Path(stream.name)
                    shutil.copyfileobj(response, stream, 1024 * 1024)
            if digest(tmp) != item["sha256"]:
                raise ValueError("SHA-256 mismatch: " + item["file"])
            tmp.replace(dest)
            return dest
        except OSError:
            if attempt == 2:
                raise
            time.sleep(2 ** attempt)
        finally:
            if tmp is not None and tmp.exists():
                tmp.unlink()
    raise RuntimeError("Could not fetch " + item["file"])


def restore(cache: Path, offline: bool) -> dict[str, Path]:
    """返回已核验的路径映射。忽略缓存内未在锁文件登记的文件。"""
    cache = cache.resolve()
    items = json.loads(LOCK.read_text(encoding="utf-8"))
    with ThreadPoolExecutor(max_workers=4) as pool:
        paths = list(pool.map(lambda item: fetch(cache, item, offline), items))
    print("Verified", len(paths), "dependencies.")
    return {item["file"]: file for item, file in zip(items, paths)}

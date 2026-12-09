"""POC CLI: 按番号刮削输出 JSON; --actor 刮演员; --verify-images 实测图片 URL 下载.

用法(在 poc/sidecar/.venv 内):
  python scrape_cli.py --code ABP-340
  python scrape_cli.py --code SSIS-001 --proxy http://127.0.0.1:7890
  python scrape_cli.py --actor 示例演员 --sites gfriends
  python scrape_cli.py --verify-only --url <img> --referer <src>
"""
from __future__ import annotations

import argparse
import asyncio
import json

from poc_core import censored_route, scrape_actor, scrape_code, verify_images


def main() -> int:
    ap = argparse.ArgumentParser(description="amane scrape-only POC CLI")
    ap.add_argument("--code", help="番号, 如 ABP-340")
    ap.add_argument("--actor", help="演员名")
    ap.add_argument("--proxy", default=None, help="HTTP 代理, 如 http://127.0.0.1:7890")
    ap.add_argument("--sites", nargs="*", default=None, help="覆盖默认站点路由")
    ap.add_argument("--verify-images", action="store_true", help="下载校验返回的封面/剧照 URL")
    ap.add_argument("--verify-only", action="store_true", help="仅验证 --url 指定的图片")
    ap.add_argument("--url", nargs="*", default=None)
    ap.add_argument("--referer", default=None)
    ap.add_argument("--out", default=None, help="结果写入 JSON 文件")
    args = ap.parse_args()

    if args.verify_only:
        out = asyncio.run(verify_images(args.url or [], referer=args.referer, proxy=args.proxy))
        print(json.dumps(out, ensure_ascii=False, indent=2))
        return 0

    if args.code:
        res = asyncio.run(scrape_code(args.code, proxy=args.proxy, sites=args.sites or None))
        if args.verify_images:
            md = res["metadata"]
            urls = [u for k in ("poster_urls", "thumb_urls", "extrafanart") for u in (md.get(k) or [])][:4]
            res["image_check"] = asyncio.run(verify_images(urls, referer=md.get("source_url"), proxy=args.proxy))
        payload = res
    elif args.actor:
        payload = asyncio.run(scrape_actor(args.actor, proxy=args.proxy, sites=args.sites or None))
        payload["censored_route"] = censored_route() if args.sites is None else args.sites
    else:
        ap.error("需要 --code 或 --actor 或 --verify-only")

    text = json.dumps(payload, ensure_ascii=False, indent=2)
    if args.out:
        with open(args.out, "w", encoding="utf-8") as f:
            f.write(text)
        print(f"written: {args.out}")
    print(text[:4000])
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

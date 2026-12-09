# 从 publish-v2 真实库生成 publish-dev 和谐演示库：文本等长示例化、占位封面，番号保留真实。
# 用法：先关闭 dev 版应用，再 python make-demo-db.py
import os
import random
import shutil
import sqlite3
import sys

from PIL import Image, ImageDraw, ImageFont

ROOT = os.path.dirname(os.path.abspath(__file__))
SRC = os.path.join(ROOT, 'publish-v2', 'movies.db')
DST = os.path.join(ROOT, 'publish-dev', 'movies.db')
SRC_POSTERS = os.path.join(ROOT, 'publish-v2', 'posters')
DST_POSTERS = os.path.join(ROOT, 'publish-dev', 'posters')

KEEP_TAGS = {
    '4K', '720P', 'OL', 'FC2PPV', '單體作品', '単体作品', '独占配信', '獨占配信',
    '配信専用', '系列作', '企劃', '剧情向', '劇情', '收藏中', '高清', '高清画质',
    '高畫質', 'ハイビジョン', 'フルハイビジョン(FHD)', '美少女', '長身',
}
DROP_SETTINGS = {'amane_base', 'amane_token', 'amane_exe'}
PALETTE = [
    ((174, 246, 160), (82, 153, 77)),
    ((218, 141, 237), (170, 88, 154)),
    ((142, 180, 229), (100, 89, 168)),
    ((234, 212, 155), (154, 169, 84)),
]
FONT_CANDIDATES = [
    os.path.join(ROOT, 'DejaVuSans-Bold.ttf'),
    'C:/Windows/Fonts/arialbd.ttf',
]


def rep(base, n):
    if n <= 0:
        return ''
    return (base * (n // len(base) + 1))[:n]


def font(size):
    for p in FONT_CANDIDATES:
        if os.path.exists(p):
            return ImageFont.truetype(p, size)
    return ImageFont.load_default()


def placeholder(path, size, top, bottom, code, label):
    w, h = size
    im = Image.new('RGB', (w, h))
    d = ImageDraw.Draw(im)
    for y in range(h):
        t = y / max(1, h - 1)
        d.line([(0, y), (w, y)], fill=tuple(int(a + (b - a) * t) for a, b in zip(top, bottom)))
    d.rectangle([5, 5, w - 6, h - 6], outline=(255, 255, 255), width=2)
    m = min(w, h)
    f1, f2 = font(int(m * 0.12)), font(int(m * 0.052))
    d.text((w / 2, h * 0.42), code, font=f1, fill=(255, 255, 255), anchor='mm')
    d.text((w / 2, h * 0.59), label, font=f2, fill=(255, 255, 255), anchor='mm')
    im.save(path, quality=90)


def main():
    if not os.path.exists(SRC):
        sys.exit('缺少真实库：' + SRC)
    if os.path.exists(DST):
        shutil.copyfile(DST, DST + '.prev')
    shutil.copyfile(SRC, DST)

    src = sqlite3.connect(SRC)
    src.row_factory = sqlite3.Row
    db = sqlite3.connect(DST)
    db.row_factory = sqlite3.Row

    names = [r['name'] for r in src.execute('SELECT name FROM tags ORDER BY name')]
    used = {r['tag'] for r in src.execute('SELECT DISTINCT tag FROM movie_tags')}
    tagmap = {}
    n = 0
    for name in names:
        if name in KEEP_TAGS:
            tagmap[name] = name
        else:
            n += 1
            tagmap[name] = f'示例标签{n}'
    kept = [t for t in names if t in KEEP_TAGS]
    new_tags = sorted(set(kept) | {tagmap[t] for t in used})

    rng = random.Random(20261127)
    movies = src.execute('SELECT * FROM movies ORDER BY id').fetchall()
    for r in movies:
        year = 2015 + rng.randrange(12)
        month = 1 + rng.randrange(12)
        day = 1 + rng.randrange(28)
        db.execute(
            'UPDATE movies SET title=?, original_title=?, director=?, cast=?, company=?, series=?, label=?, review=?, comment=?, source=?, year=?, release_date=? WHERE id=?',
            (rep('示例作品标题文本', len(r['title'])), rep('示例作品原题文本', len(r['original_title'])),
             rep('示例監督名', len(r['director'])), rep('示例演员名', len(r['cast'])),
             rep('示例厂商', len(r['company'])), rep('示例系列名', len(r['series'])),
             rep('SAMPLELABEL', len(r['label'])),
             rep('这是用于开发迭代的示例简介文本，不含真实内容。', len(r['review'])),
             rep('示例备注文本', len(r['comment'])), 'demo', year, f'{year}-{month:02d}-{day:02d}', r['id']))
    for old, new in tagmap.items():
        if old != new:
            db.execute('UPDATE movie_tags SET tag=? WHERE tag=?', (new, old))
    db.execute('DELETE FROM tags')
    db.executemany('INSERT INTO tags(name) VALUES(?)', [(t,) for t in new_tags])
    for r in src.execute('SELECT * FROM tag_group').fetchall():
        db.execute('UPDATE tag_group SET tag=? WHERE tag=?', (tagmap.get(r['tag'], r['tag']), r['tag']))
    db.execute('DELETE FROM tag_rules')
    db.execute('DELETE FROM scrape_jobs')
    db.execute('DELETE FROM tag_composites')
    db.execute('DELETE FROM actor_category')
    # 隐藏标签与系列规则存的是真实名称，脱敏库里直接清空（应用启动迁移会按需重建表）
    for tbl in ('tag_hidden', 'series_rules'):
        if db.execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name=?", (tbl,)).fetchone():
            db.execute('DELETE FROM ' + tbl)
    db.execute("UPDATE attachments SET source_url=''")
    for k in DROP_SETTINGS:
        db.execute('DELETE FROM settings WHERE key=?', (k,))
    db.commit()

    ids = [r['id'] for r in movies]
    if os.path.isdir(DST_POSTERS):
        for d in os.listdir(DST_POSTERS):
            if d not in {str(i) for i in ids}:
                shutil.rmtree(os.path.join(DST_POSTERS, d))
    n_img = 0
    for i, r in enumerate(movies):
        sdir = os.path.join(SRC_POSTERS, str(r['id']))
        ddir = os.path.join(DST_POSTERS, str(r['id']))
        if os.path.isdir(ddir):
            shutil.rmtree(ddir)
        os.makedirs(ddir, exist_ok=True)
        top, bottom = PALETTE[i % len(PALETTE)]
        files = sorted(os.listdir(sdir)) if os.path.isdir(sdir) else []
        hl = 0
        for f in files:
            with Image.open(os.path.join(sdir, f)) as im:
                size = im.size
            if f.startswith('poster_'):
                label = 'DEV POSTER'
            elif f.startswith('thumb_'):
                label = 'DEV THUMB'
            else:
                label = f'DEV SAMPLE {hl}'
                hl += 1
            placeholder(os.path.join(ddir, f), size, top, bottom, r['code'], label)
            n_img += 1
    db.close()
    src.close()
    print(f'movies={len(movies)} codes=' + ','.join(r['code'] for r in movies))
    print(f'tags kept={len(kept)} masked={n} total={len(new_tags)} attachments={n_img} placeholders')
    print('旧库备份：movies.db.prev')


if __name__ == '__main__':
    main()
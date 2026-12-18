/* LaserStudio · 极简 TrueType 轮廓提取
 * 从 .ttf 解析 cmap / loca / glyf / hmtx，把字形二次贝塞尔采样成折线。
 * 无第三方依赖，浏览器与 Node 均可加载。字体坐标系 Y 向上、单位为 font unit。
 */
(function (global) {
  "use strict";

  function u8(d, o) { return d[o]; }
  function u16(d, o) { return (d[o] << 8) | d[o + 1]; }
  function i16(d, o) { const v = u16(d, o); return v >= 0x8000 ? v - 0x10000 : v; }
  function u32(d, o) { return ((d[o] << 24) | (d[o + 1] << 16) | (d[o + 2] << 8) | d[o + 3]) >>> 0; }
  function i32(d, o) { const v = u32(d, o); return v | 0; }

  function quadPoint(p0, p1, p2, t) {
    const u = 1 - t;
    return [
      u * u * p0[0] + 2 * u * t * p1[0] + t * t * p2[0],
      u * u * p0[1] + 2 * u * t * p1[1] + t * t * p2[1],
    ];
  }

  function sampleQuad(p0, p1, p2, out) {
    const chord = Math.hypot(p2[0] - p0[0], p2[1] - p0[1]);
    const ctrl = Math.hypot(p1[0] - p0[0], p1[1] - p0[1]) + Math.hypot(p2[0] - p1[0], p2[1] - p1[1]);
    const n = Math.max(3, Math.min(24, Math.ceil((ctrl + chord) * 0.04)));
    for (let i = 1; i <= n; i++) out.push(quadPoint(p0, p1, p2, i / n));
  }

  /** 将一条 TrueType 轮廓点列（on/off 二次）采样为折线，不含重复闭合点 */
  function contourToPoly(pts) {
    if (!pts.length) return [];
    const n = pts.length;
    // 1) 相邻两个 off-curve 之间补隐含 on-curve 中点
    const seq = [];
    for (let i = 0; i < n; i++) {
      const cur = pts[i], next = pts[(i + 1) % n];
      seq.push({ x: cur[0], y: cur[1], on: !!cur[2] });
      if (!cur[2] && !next[2]) {
        seq.push({ x: (cur[0] + next[0]) / 2, y: (cur[1] + next[1]) / 2, on: true });
      }
    }
    // 2) 起点必须是 on-curve
    let startIdx = -1;
    for (let i = 0; i < seq.length; i++) if (seq[i].on) { startIdx = i; break; }
    if (startIdx < 0) return [];
    const m = seq.length;
    const at = k => seq[(startIdx + k) % m];
    const out = [[at(0).x, at(0).y]];
    let k = 1;
    while (k < m) {
      const p = at(k);
      if (p.on) {
        out.push([p.x, p.y]);
        k++;
        continue;
      }
      // off-curve：终点为下一个 on-curve（补点后必然成立，环回起点）
      const q = at(k + 1);
      if (!q.on) { k++; continue; }
      const start = out[out.length - 1];
      sampleQuad([start[0], start[1]], [p.x, p.y], [q.x, q.y], out);
      k += 2;
    }
    // 去掉与首点重合的末点
    if (out.length > 1) {
      const a = out[0], b = out[out.length - 1];
      if (Math.hypot(a[0] - b[0], a[1] - b[1]) < 1e-6) out.pop();
    }
    return out.length >= 3 ? out : [];
  }

  function parseSimpleGlyph(d, off, end) {
    const numberOfContours = i16(d, off);
    off += 10; // skip xMin yMin xMax yMax
    const endPts = [];
    for (let i = 0; i < numberOfContours; i++) { endPts.push(u16(d, off)); off += 2; }
    const nPts = numberOfContours ? endPts[numberOfContours - 1] + 1 : 0;
    const instrLen = u16(d, off); off += 2 + instrLen;
    const flags = new Uint8Array(nPts);
    for (let i = 0; i < nPts; ) {
      const f = u8(d, off++); flags[i++] = f;
      if (f & 8) {
        let r = u8(d, off++);
        while (r-- > 0 && i < nPts) flags[i++] = f;
      }
    }
    const xs = new Int16Array(nPts);
    let x = 0;
    for (let i = 0; i < nPts; i++) {
      const f = flags[i];
      if (f & 2) {
        const dx = u8(d, off++);
        x += (f & 16) ? dx : -dx;
      } else if (!(f & 16)) {
        x += i16(d, off); off += 2;
      }
      xs[i] = x;
    }
    const ys = new Int16Array(nPts);
    let y = 0;
    for (let i = 0; i < nPts; i++) {
      const f = flags[i];
      if (f & 4) {
        const dy = u8(d, off++);
        y += (f & 32) ? dy : -dy;
      } else if (!(f & 32)) {
        y += i16(d, off); off += 2;
      }
      ys[i] = y;
    }
    const contours = [];
    let start = 0;
    for (let c = 0; c < numberOfContours; c++) {
      const stop = endPts[c];
      const pts = [];
      for (let i = start; i <= stop; i++) pts.push([xs[i], ys[i], !!(flags[i] & 1)]);
      const poly = contourToPoly(pts);
      if (poly.length) contours.push(poly);
      start = stop + 1;
    }
    return contours;
  }

  function parseCompositeGlyph(d, off, font, depth) {
    if (depth > 8) return [];
    const contours = [];
    let flags = 0;
    do {
      flags = u16(d, off); off += 2;
      const glyphIndex = u16(d, off); off += 2;
      let dx = 0, dy = 0;
      if (flags & 1) { // ARG_1_AND_2_ARE_WORDS
        if (flags & 2) { dx = i16(d, off); dy = i16(d, off + 2); off += 4; }
        else { off += 4; }
      } else {
        if (flags & 2) { dx = i8(d, off); dy = i8(d, off + 1); off += 2; }
        else { off += 2; }
      }
      let a = 1, b = 0, c = 0, e = 1;
      if (flags & 8) { a = e = f2dot14(d, off); off += 2; }
      else if (flags & 0x40) { a = f2dot14(d, off); e = f2dot14(d, off + 2); off += 4; }
      else if (flags & 0x80) {
        a = f2dot14(d, off); b = f2dot14(d, off + 2);
        c = f2dot14(d, off + 4); e = f2dot14(d, off + 6); off += 8;
      }
      const sub = font._glyphContours(glyphIndex, depth + 1);
      for (const pl of sub) {
        contours.push(pl.map(p => [a * p[0] + c * p[1] + dx, b * p[0] + e * p[1] + dy]));
      }
    } while (flags & 0x20);
    return contours;
  }

  function i8(d, o) { const v = d[o]; return v >= 0x80 ? v - 0x100 : v; }
  function f2dot14(d, o) { return i16(d, o) / 16384; }

  function parseCmap(d, off) {
    const n = u16(d, off + 2);
    let best = null, bestScore = -1;
    for (let i = 0; i < n; i++) {
      const rec = off + 4 + i * 8;
      const platform = u16(d, rec), encoding = u16(d, rec + 2);
      const subOff = off + u32(d, rec + 4);
      const fmt = u16(d, subOff);
      let score = -1;
      if (platform === 3 && encoding === 10 && fmt === 12) score = 5;
      else if (platform === 3 && encoding === 1 && fmt === 4) score = 4;
      else if (platform === 0 && fmt === 12) score = 3;
      else if (platform === 0 && fmt === 4) score = 2;
      else if (fmt === 4) score = 1;
      else if (fmt === 12) score = 1;
      if (score > bestScore) { bestScore = score; best = { fmt, off: subOff }; }
    }
    return best;
  }

  function cmapLookup(cmap, d, code) {
    if (!cmap) return 0;
    if (cmap.fmt === 4) {
      const o = cmap.off;
      const segX2 = u16(d, o + 6);
      const seg = segX2 / 2;
      const endO = o + 14;
      const startO = endO + segX2 + 2;
      const deltaO = startO + segX2;
      const rangeO = deltaO + segX2;
      for (let i = 0; i < seg; i++) {
        const end = u16(d, endO + i * 2);
        if (code > end) continue;
        const start = u16(d, startO + i * 2);
        if (code < start) return 0;
        const delta = u16(d, deltaO + i * 2);
        const ro = u16(d, rangeO + i * 2);
        if (ro === 0) return (code + delta) & 0xFFFF;
        const giO = rangeO + i * 2 + ro + (code - start) * 2;
        if (giO + 1 >= d.length) return 0;
        const g = u16(d, giO);
        return g === 0 ? 0 : (g + delta) & 0xFFFF;
      }
      return 0;
    }
    if (cmap.fmt === 12) {
      const o = cmap.off;
      const nGroups = u32(d, o + 12);
      for (let i = 0; i < nGroups; i++) {
        const g0 = o + 16 + i * 12;
        const start = u32(d, g0), end = u32(d, g0 + 4), startGid = u32(d, g0 + 8);
        if (code < start) return 0;
        if (code <= end) return startGid + (code - start);
      }
      return 0;
    }
    return 0;
  }

  class LSFont {
    /** @param {ArrayBuffer|Uint8Array} source */
    constructor(source) {
      const d = source instanceof Uint8Array ? source : new Uint8Array(source);
      this.data = d;
      this.tables = {};
      const numTables = u16(d, 4);
      let off = 12;
      for (let i = 0; i < numTables; i++) {
        const tag = String.fromCharCode(d[off], d[off + 1], d[off + 2], d[off + 3]);
        this.tables[tag] = { off: u32(d, off + 8), len: u32(d, off + 12) };
        off += 16;
      }
      const head = this.tables.head;
      if (!head) throw new Error("不是有效的 TrueType 字体（缺 head 表）");
      this.unitsPerEm = u16(d, head.off + 18) || 1000;
      this.indexToLocFormat = i16(d, head.off + 50);
      const maxp = this.tables.maxp;
      this.numGlyphs = maxp ? u16(d, maxp.off + 4) : 0;
      const hhea = this.tables.hhea;
      this.numberOfHMetrics = hhea ? u16(d, hhea.off + 34) : 0;
      this.ascender = hhea ? i16(d, hhea.off + 4) : Math.round(this.unitsPerEm * 0.8);
      this.descender = hhea ? i16(d, hhea.off + 6) : -Math.round(this.unitsPerEm * 0.2);
      this.lineGap = hhea ? i16(d, hhea.off + 8) : 0;
      this._cmap = parseCmap(d, this.tables.cmap ? this.tables.cmap.off : 0);
      this._glyphCache = new Map();
      this._name = null;
    }

    get familyName() {
      if (this._name !== null) return this._name;
      this._name = "Font";
      const t = this.tables.name;
      if (!t) return this._name;
      const d = this.data, o = t.off;
      const count = u16(d, o + 2), strOff = u16(d, o + 4);
      let fam = null, sub = null, fam3 = null, sub3 = null;
      for (let i = 0; i < count; i++) {
        const rec = o + 6 + i * 12;
        // nameRecord: platformID, encodingID, languageID, nameID, length, offset
        const pid = u16(d, rec), nid = u16(d, rec + 6), len = u16(d, rec + 8), so = u16(d, rec + 10);
        if (nid !== 1 && nid !== 2) continue;
        const raw = d.subarray(o + strOff + so, o + strOff + so + len);
        let s = "";
        if (pid === 3) {
          for (let k = 0; k + 1 < raw.length; k += 2) s += String.fromCharCode((raw[k] << 8) | raw[k + 1]);
        } else {
          for (let k = 0; k < raw.length; k++) s += String.fromCharCode(raw[k]);
        }
        s = s.replace(/\s+/g, " ").trim();
        if (nid === 1) { if (pid === 3) fam3 = fam3 || s; else fam = fam || s; }
        if (nid === 2) { if (pid === 3) sub3 = sub3 || s; else sub = sub || s; }
      }
      this._name = fam3 || fam || "Font";
      this._subfamily = sub3 || sub || "Regular";
      return this._name;
    }

    get subfamilyName() {
      this.familyName;
      return this._subfamily || "Regular";
    }

    glyphIndex(codePoint) {
      return cmapLookup(this._cmap, this.data, codePoint);
    }

    advanceWidth(gid) {
      const d = this.data, t = this.tables.hmtx;
      if (!t) return this.unitsPerEm / 2;
      const n = this.numberOfHMetrics;
      if (n <= 0) return this.unitsPerEm / 2;
      const i = Math.min(gid, n - 1);
      return u16(d, t.off + i * 4);
    }

    _locaRange(gid) {
      const d = this.data, t = this.tables.loca;
      if (!t || gid < 0 || gid >= this.numGlyphs) return null;
      if (this.indexToLocFormat === 0) {
        return { start: u16(d, t.off + gid * 2) * 2, end: u16(d, t.off + gid * 2 + 2) * 2 };
      }
      return { start: u32(d, t.off + gid * 4), end: u32(d, t.off + gid * 4 + 4) };
    }

    /** 字形轮廓（font units，Y 向上），每条轮廓是 [x,y][] */
    glyphContours(gid) {
      return this._glyphContours(gid, 0);
    }

    _glyphContours(gid, depth) {
      if (gid <= 0 || gid >= this.numGlyphs) return [];
      if (this._glyphCache.has(gid)) return this._glyphCache.get(gid);
      const rng = this._locaRange(gid);
      if (!rng || rng.end <= rng.start) { this._glyphCache.set(gid, []); return []; }
      const g = this.tables.glyf;
      if (!g) { this._glyphCache.set(gid, []); return []; }
      const off = g.off + rng.start;
      const d = this.data;
      const numberOfContours = i16(d, off);
      let contours;
      try {
        contours = numberOfContours >= 0
          ? parseSimpleGlyph(d, off, g.off + rng.end)
          : parseCompositeGlyph(d, off + 10, this, depth);
      } catch (e) {
        contours = [];
      }
      this._glyphCache.set(gid, contours);
      return contours;
    }

    /**
     * 排版文本 → 轮廓折线（单位 mm，Y 向下，原点在文本块左上）
     * opts: { sizeMm, letterSpacingMm, lineHeightMm, align: 'left'|'center'|'right' }
     * 返回 { polys: number[][][], widthMm, heightMm }
     */
    layout(text, opts) {
      const o = opts || {};
      const sizeMm = o.sizeMm > 0 ? o.sizeMm : 10;
      const tracking = o.letterSpacingMm || 0;
      const lineH = o.lineHeightMm > 0 ? o.lineHeightMm : sizeMm * 1.35;
      const align = o.align || "left";
      const s = sizeMm / this.unitsPerEm;
      const lines = String(text == null ? "" : text).replace(/\r\n?/g, "\n").split("\n");
      const polys = [];
      let maxW = 0;
      const lineWidths = [];

      for (let li = 0; li < lines.length; li++) {
        const line = lines[li];
        const baseline = li * lineH + this.ascender * s;
        let pen = 0;
        for (const ch of line) {
          const cp = ch.codePointAt(0);
          const gid = this.glyphIndex(cp);
          const adv = this.advanceWidth(gid) * s + tracking;
          if (gid > 0) {
            const contours = this.glyphContours(gid);
            for (const pl of contours) {
              if (pl.length < 3) continue;
              polys.push(pl.map(p => [pen + p[0] * s, baseline - p[1] * s]));
            }
          }
          pen += adv;
        }
        const w = Math.max(0, pen - tracking);
        lineWidths.push(w);
        if (w > maxW) maxW = w;
      }

      // 对齐：按每条轮廓所属行平移
      if (align === "center" || align === "right") {
        for (const pl of polys) {
          let cy = 0;
          for (const p of pl) cy += p[1];
          cy /= pl.length;
          const li = Math.max(0, Math.min(lines.length - 1, Math.floor(cy / lineH + 0.5)));
          const dx = align === "center" ? (maxW - lineWidths[li]) / 2
            : align === "right" ? (maxW - lineWidths[li]) : 0;
          if (dx) for (const p of pl) p[0] += dx;
        }
      }

      const heightMm = lines.length > 0
        ? (lines.length - 1) * lineH + (this.ascender - this.descender) * s
        : 0;
      return { polys, widthMm: maxW, heightMm };
    }
  }

  /** 从 URL/路径加载字体 */
  LSFont.load = async function (url) {
    const res = await fetch(url);
    if (!res.ok) throw new Error("字体加载失败：" + res.status);
    return new LSFont(await res.arrayBuffer());
  };

  /** 从 File/Blob 加载 */
  LSFont.fromBlob = async function (blob) {
    return new LSFont(await blob.arrayBuffer());
  };

  global.LSFont = LSFont;
  if (typeof module !== "undefined" && module.exports) module.exports = LSFont;
})(typeof window !== "undefined" ? window : globalThis);

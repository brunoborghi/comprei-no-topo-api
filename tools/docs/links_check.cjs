#!/usr/bin/env node
// Confere os links relativos da documentação: o arquivo existe, a âncora existe,
// e as páginas de produto e de ajuda não citam caminho de código.
// Links externos ficam de fora: falham por motivo que não é do repositório.
'use strict';

const fs = require('fs');
const path = require('path');

const ROOTS = ['docs', '.agents'];
const FILES = ['README.md', 'AGENTS.md'];
const PLAIN = ['docs/produto/', 'docs/ajuda/'];

function walk(dir, out = []) {
  if (!fs.existsSync(dir)) return out;
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.posix.join(dir, entry.name);
    if (entry.isDirectory()) walk(full, out);
    else if (entry.name.endsWith('.md')) out.push(full);
  }
  return out;
}

// Tira o que não é texto corrido: blocos e trechos de código não têm link nem título.
function prose(text) {
  return text
    .replace(/\r\n/g, '\n')
    .replace(/^(```|~~~)[^\n]*\n[\s\S]*?\n\1[^\n]*$/gm, (block) => block.replace(/[^\n]/g, ''))
    .replace(/`[^`\n]*`/g, (code) => ' '.repeat(code.length));
}

// O mesmo identificador que o GitHub dá a um título.
function slug(heading) {
  return heading
    .replace(/!?\[([^\]]*)\]\([^)]*\)/g, '$1')
    .replace(/[`*_~]/g, (c) => (c === '_' ? '_' : ''))
    .trim()
    .toLowerCase()
    .replace(/[^\p{L}\p{N}\p{M}\s_-]/gu, '')
    .replace(/\s/g, '-');
}

// Os títulos da página, na ordem, fora dos blocos de código.
function headings(text) {
  const clean = text.replace(/\r\n/g, '\n').replace(/^(```|~~~)[^\n]*\n[\s\S]*?\n\1[^\n]*$/gm, '');
  return [...clean.matchAll(/^#{1,6}\s+(.+?)\s*#*\s*$/gm)].map((m) => m[1]);
}

function anchors(text) {
  const seen = new Map();
  const out = new Set();
  for (const heading of headings(text)) {
    const base = slug(heading);
    const n = seen.get(base) || 0;
    seen.set(base, n + 1);
    out.add(n ? `${base}-${n}` : base);
  }
  for (const m of text.matchAll(/<a\s+(?:id|name)="([^"]+)"/g)) out.add(m[1]);
  return out;
}

function links(text) {
  const out = [];
  const body = prose(text);
  const lines = body.split('\n');
  lines.forEach((line, i) => {
    for (const m of line.matchAll(/!?\[[^\]]*\]\(\s*<?([^)\s>]+)>?(?:\s+"[^"]*")?\s*\)/g)) {
      out.push({ href: m[1], line: i + 1 });
    }
  });
  return out;
}

function external(href) {
  return /^[a-z][a-z0-9+.-]*:/i.test(href) || href.startsWith('//');
}

// `read(file)` devolve o texto ou null; `exists(p)` diz se há arquivo ou pasta.
function check(files, read, exists) {
  const problems = [];
  const cache = new Map();
  const anchorsOf = (file) => {
    if (!cache.has(file)) cache.set(file, anchors(read(file) || ''));
    return cache.get(file);
  };
  for (const file of files) {
    const text = read(file);
    if (text === null) continue;
    for (const { href, line } of links(text)) {
      if (external(href)) continue;
      const cut = href.indexOf('#');
      const rawPath = cut < 0 ? href : href.slice(0, cut);
      const hash = cut < 0 ? null : decode(href.slice(cut + 1));
      if (rawPath.startsWith('/')) {
        problems.push(`${file}:${line}: link absoluto "${href}"; use caminho relativo`);
        continue;
      }
      const target = rawPath
        ? path.posix.normalize(path.posix.join(path.posix.dirname(file), decode(rawPath)))
        : file;
      if (rawPath && !exists(target)) {
        problems.push(`${file}:${line}: "${href}" aponta para ${target}, que não existe`);
        continue;
      }
      if (hash && target.endsWith('.md') && !anchorsOf(target).has(hash.toLowerCase())) {
        problems.push(`${file}:${line}: a seção "#${hash}" não existe em ${target}`);
      }
    }
    if (PLAIN.some((prefix) => file.startsWith(prefix))) {
      const body = (read(file) || '').replace(/\r\n/g, '\n').split('\n');
      body.forEach((row, i) => {
        if (/(^|[\s(`"'/])lib\/[\w./-]+/.test(row)) {
          problems.push(`${file}:${i + 1}: página de produto ou de ajuda cita caminho de código`);
        }
      });
    }
  }
  return problems;
}

function decode(value) {
  try {
    return decodeURIComponent(value);
  } catch {
    return value;
  }
}

function documents(root = '.') {
  const at = (p) => path.posix.join(root.split(path.sep).join('/'), p);
  const found = [];
  for (const dir of ROOTS) found.push(...walk(at(dir)));
  for (const file of FILES) if (fs.existsSync(at(file))) found.push(at(file));
  return found.map((f) => path.posix.normalize(f)).sort();
}

function main() {
  const files = documents();
  const read = (f) => (fs.existsSync(f) && fs.statSync(f).isFile() ? fs.readFileSync(f, 'utf8') : null);
  const problems = check(files, read, (p) => fs.existsSync(p));
  if (problems.length) {
    for (const p of problems) console.error(p);
    console.error(`\n${problems.length} problema(s) em links da documentação.`);
    process.exit(1);
  }
  console.log(`Links da documentação: ${files.length} arquivos conferidos, nenhum problema.`);
}

module.exports = { slug, headings, anchors, links, check, documents, external };

if (require.main === module) main();

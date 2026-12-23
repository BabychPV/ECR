import { inflateRawSync, crc32 } from 'node:zlib';
import { expect } from '@playwright/test';

/** Parts of an .xlsx (zip): name → content. Only «stored» and «deflate»: the export writes no other. */
function unzip(book: Buffer): Map<string, Buffer> {
  const end = book.lastIndexOf(Buffer.from([0x50, 0x4b, 0x05, 0x06]));
  const count = book.readUInt16LE(end + 10);
  let at = book.readUInt32LE(end + 16);
  const parts = new Map<string, Buffer>();
  for (let i = 0; i < count; i += 1) {
    const method = book.readUInt16LE(at + 10);
    const size = book.readUInt32LE(at + 20);
    const nameLength = book.readUInt16LE(at + 28);
    const skip = nameLength + book.readUInt16LE(at + 30) + book.readUInt16LE(at + 32);
    const local = book.readUInt32LE(at + 42);
    const name = book.toString('utf8', at + 46, at + 46 + nameLength);
    const start = local + 30 + book.readUInt16LE(local + 26) + book.readUInt16LE(local + 28);
    const raw = book.subarray(start, start + size);
    parts.set(name, method === 8 ? inflateRawSync(raw) : Buffer.from(raw));
    at += 46 + skip;
  }
  return parts;
}

/** The same parts as a «stored» zip. */
function zip(parts: Map<string, Buffer>): Buffer {
  const chunks: Buffer[] = [];
  const central: Buffer[] = [];
  let offset = 0;
  for (const [file, data] of parts) {
    const name = Buffer.from(file, 'utf8');
    const crc = crc32(data);
    const local = Buffer.alloc(30);
    local.writeUInt32LE(0x04034b50, 0);
    local.writeUInt16LE(20, 4);
    local.writeUInt16LE(0x0800, 6);
    local.writeUInt32LE(0x00210000, 10);
    local.writeUInt32LE(crc, 14);
    local.writeUInt32LE(data.length, 18);
    local.writeUInt32LE(data.length, 22);
    local.writeUInt16LE(name.length, 26);
    const entry = Buffer.alloc(46);
    entry.writeUInt32LE(0x02014b50, 0);
    entry.writeUInt16LE(20, 4);
    entry.writeUInt16LE(20, 6);
    entry.writeUInt16LE(0x0800, 8);
    entry.writeUInt32LE(0x00210000, 12);
    entry.writeUInt32LE(crc, 16);
    entry.writeUInt32LE(data.length, 20);
    entry.writeUInt32LE(data.length, 24);
    entry.writeUInt16LE(name.length, 28);
    entry.writeUInt32LE(offset, 42);
    chunks.push(local, name, data);
    central.push(entry, name);
    offset += 30 + name.length + data.length;
  }
  const directory = Buffer.concat(central);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0);
  end.writeUInt16LE(parts.size, 8);
  end.writeUInt16LE(parts.size, 10);
  end.writeUInt32LE(directory.length, 12);
  end.writeUInt32LE(offset, 16);
  return Buffer.concat([...chunks, directory, end]);
}

/**
 * Changes a number in the cells of a workbook (exactly one cell). The export may prefix its elements (`<x:v>`), and a text cell
 * (`t="s"`) holds the index of a string, not a number: it is never taken.
 */
export function replaceNumber(book: Buffer, from: string, to: string): Buffer {
  const parts = unzip(book);
  const cell = /<((?:\w+:)?)c ([^>]*[^/])>(.*?)<\/\1c>/gs;
  let replaced = 0;
  for (const [name, data] of parts) {
    if (!name.startsWith('xl/worksheets/')) continue;
    const xml = data.toString('utf8');
    const next = xml.replace(cell, (match, prefix: string, attributes: string) => {
      if (/\bt="s"/.test(attributes)) return match;
      const value = new RegExp(`<${prefix}v>([^<]*)</${prefix}v>`).exec(match);
      if (value === null || value[1]!.trim() === '' || Number(value[1]) !== Number(from)) return match;
      replaced += 1;
      return match.replace(value[0], `<${prefix}v>${to}</${prefix}v>`);
    });
    if (next !== xml) parts.set(name, Buffer.from(next, 'utf8'));
  }
  const sheets = [...parts.keys()].filter((name) => name.startsWith('xl/worksheets/'));
  const sample = sheets.map((name) => (parts.get(name)?.toString('utf8').match(/<(?:\w+:)?c [^>]*>.{0,120}/g) ?? []).slice(0, 6).join(' '));
  expect(replaced, `number ${from} in the workbook; sheets ${sheets.join(', ')}; ${sample.join(' | ').slice(0, 1500)}`).toBe(1);
  return zip(parts);
}

import type { JSX, ReactNode } from 'react';
import { Link } from 'react-router-dom';
import type { Block, Inline, ListBlock } from './markdown';

/**
 * Renders the `markdown.ts` tree as React elements.
 *
 * ⛔ No `dangerouslySetInnerHTML`: help text is always text, never markup.
 * ⚠ Headings are shifted one level down (`#` → `<h2>`): the page's `<h1>` is "Help"
 * in `PageHeader`, and a second `<h1>` would break the hierarchy for a screen reader.
 */
export interface HelpLinkResolver {
  /** An internal link (`04-dokument.md#…`) → an app path; `undefined` — external. */
  internal: (href: string) => string | undefined;
  /** A relative screenshot path → a file URL. */
  image: (src: string) => string | undefined;
}

function renderInline(nodes: readonly Inline[], resolve: HelpLinkResolver): ReactNode[] {
  return nodes.map((node, index) => {
    switch (node.kind) {
      case 'text':
        return node.text;
      case 'strong':
        return <strong key={index}>{renderInline(node.children, resolve)}</strong>;
      case 'code':
        return <code key={index}>{node.text}</code>;
      case 'image': {
        const src = resolve.image(node.src);
        return src === undefined ? null : <img key={index} src={src} alt={node.alt} loading="lazy" />;
      }
      case 'link': {
        const to = resolve.internal(node.href);
        return to === undefined ? (
          <a key={index} href={node.href} target="_blank" rel="noopener noreferrer">
            {renderInline(node.children, resolve)}
          </a>
        ) : (
          <Link key={index} to={to}>
            {renderInline(node.children, resolve)}
          </Link>
        );
      }
    }
  });
}

function renderList(list: ListBlock, resolve: HelpLinkResolver, key: number | string): JSX.Element {
  const items = list.items.map((item, index) => (
    <li key={index}>
      {renderInline(item.inline, resolve)}
      {item.children.map((child, childIndex) => renderList(child, resolve, childIndex))}
    </li>
  ));
  return list.ordered ? (
    <ol key={key} start={list.start === 1 ? undefined : list.start}>
      {items}
    </ol>
  ) : (
    <ul key={key}>{items}</ul>
  );
}

function renderBlock(block: Block, resolve: HelpLinkResolver, key: number): ReactNode {
  switch (block.kind) {
    case 'heading': {
      const level = Math.min(block.level + 1, 6);
      const Tag = `h${String(level)}` as 'h2' | 'h3' | 'h4' | 'h5' | 'h6';
      return (
        <Tag key={key} id={block.id} tabIndex={-1}>
          {renderInline(block.inline, resolve)}
        </Tag>
      );
    }
    case 'paragraph':
      return <p key={key}>{renderInline(block.inline, resolve)}</p>;
    case 'figure': {
      const src = resolve.image(block.src);
      return src === undefined ? null : (
        <figure key={key}>
          <img src={src} alt={block.alt} loading="lazy" />
        </figure>
      );
    }
    case 'table':
      return (
        <div key={key} className="ecr-help-table">
          <table>
            <thead>
              <tr>
                {block.header.map((cell, index) => (
                  <th key={index} scope="col">
                    {renderInline(cell, resolve)}
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {block.rows.map((row, rowIndex) => (
                <tr key={rowIndex}>
                  {row.map((cell, index) => (
                    <td key={index}>{renderInline(cell, resolve)}</td>
                  ))}
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      );
    case 'list':
      return renderList(block, resolve, key);
  }
}

export function HelpMarkdown({ blocks, resolve }: { blocks: readonly Block[]; resolve: HelpLinkResolver }): JSX.Element {
  return <div className="ecr-help-content">{blocks.map((block, index) => renderBlock(block, resolve, index))}</div>;
}

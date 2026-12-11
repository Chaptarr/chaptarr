export default function getBookColumnsForMediaType(columns, mediaType) {
  return mediaType === 'ebook' ? columns.filter((column) => column.name !== 'narrator') : columns;
}

export function preserveNarratorColumn(previousColumns, columns) {
  const index = previousColumns?.findIndex((column) => column.name === 'narrator') ?? -1;
  if (index < 0 || columns.some((column) => column.name === 'narrator')) {
    return columns;
  }

  const result = [...columns];
  result.splice(index, 0, previousColumns[index]);
  return result;
}

export function getBookSortKeyForMediaType(sortKey, mediaType) {
  return mediaType === 'ebook' && sortKey === 'narrator' ? 'title' : sortKey;
}

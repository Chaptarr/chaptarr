const utf8 = new TextEncoder();

export default function getBookFilingKey(book, sortKey) {
  const key = (sortKey === 'authorTitle' ? book.filingAuthorName : book.filingTitle) ?? '';
  // Compare the server's Unicode key in UTF-8 byte order, matching SQLite BINARY and PostgreSQL C.
  // Never normalize or sort by the rendered title in the browser.
  if ((/^[ -~]*$/).test(key)) {
    return key;
  }

  let ordered = '';
  for (const byte of utf8.encode(key)) {
    ordered += String.fromCharCode(byte);
  }

  return ordered;
}

export function getBookFilingBucket(book, sortKey) {
  return (sortKey === 'authorTitle' ? book.filingAuthorBucket : book.filingBucket) ?? '#';
}

export function getBookFilingIndex(items, sortKey, bucket) {
  return items.findIndex((book) => getBookFilingBucket(book, sortKey) === bucket);
}

export function trackRequest(requests, key, entry) {
  requests.set(key, entry);
  entry.promise.always(() => {
    if (requests.get(key) === entry) {
      requests.delete(key);
    }
  });
}

export function detachRequests(requests, matches) {
  const detached = [];
  for (const [key, entry] of requests) {
    if (matches(entry)) {
      requests.delete(key);
      detached.push(entry);
    }
  }
  return detached;
}

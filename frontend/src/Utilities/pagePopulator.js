let currentPopulator = null;
let currentReasons = [];

export const bookLibraryRefreshReasons = ['bookSync', 'authorUpdated'];

export function registerPagePopulator(populator, reasons = []) {
  currentPopulator = populator;
  currentReasons = reasons;
}

export function unregisterPagePopulator(populator) {
  if (currentPopulator === populator) {
    currentPopulator = null;
    currentReasons = [];
  }
}

export function repopulatePage(reason, ...args) {
  if (currentPopulator && (!reason || currentReasons.includes(reason))) {
    currentPopulator(...args);
  }
}

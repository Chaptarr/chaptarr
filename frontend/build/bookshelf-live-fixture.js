import { createMemoryHistory } from 'history';
import React from 'react';
import ReactDOM from 'react-dom';
import { Provider } from 'react-redux';
import { Router } from 'react-router-dom';
import BookshelfConnector from 'Bookshelf/BookshelfConnector';
import SignalRConnector from 'Components/SignalRConnector';
import { setSelectedMediaType } from 'Store/Actions/appActions';
import { removeItem, set, updateItem } from 'Store/Actions/baseActions';
import createAppStore from 'Store/createAppStore';
import { fetchTranslations } from 'Utilities/String/translate';

import 'Styles/scaffolding.css';

const root = document.getElementById('root');
const history = createMemoryHistory();
const store = createAppStore(history);
const signalR = new SignalRConnector.WrappedComponent({
  dispatchUpdateItem: (resource) => store.dispatch(updateItem(resource)),
  dispatchRemoveItem: (resource) => store.dispatch(removeItem(resource))
});

let sortCalls = 0;

window.shelfFixture = {
  sortCalls: () => sortCalls,
  async start(authors) {
    await fetchTranslations();
    store.dispatch(set({
      section: 'authors',
      items: authors,
      sortPredicates: {
        ...store.getState().authors.sortPredicates,
        sortName: (author) => {
          sortCalls++;
          return author.sortName;
        }
      },
      itemMap: Object.fromEntries(authors.map((author, index) => [author.id, index])),
      isPopulated: true
    }));
    this.mount();
  },
  mount() {
    ReactDOM.render(
      <Provider store={store}>
        <Router history={history}>
          <BookshelfConnector />
        </Router>
      </Provider>,
      root
    );
  },
  unmount: () => ReactDOM.unmountComponentAtNode(root),
  switchFormat: (mediaType) => store.dispatch(setSelectedMediaType({ mediaType })),
  receive: (message) => signalR.handleBook(message),
  receiveAuthor: (message) => signalR.handleAuthor(message),
  removeBook: (id) => store.dispatch(removeItem({ section: 'books', id })),
  state: () => store.getState().bookshelf
};

import React from 'react';
import ReactDOM from 'react-dom';
import { Provider } from 'react-redux';
import { applyMiddleware, createStore } from 'redux';
import AppUpdatedModalContentConnector from 'App/AppUpdatedModalContentConnector';
import UpdateSettings from 'Settings/General/UpdateSettings';
import themes from 'Styles/Themes';
import { fetchTranslations } from 'Utilities/String/translate';

import 'Styles/globals.css';
import '../src/index.css';
import '../src/polyfills';

window.renderPopup = (items, prevVersion, theme, version = '0.9.991', error = null) => {
  ReactDOM.unmountComponentAtNode(document.getElementById('root'));
  Object.entries(themes[theme]).forEach(([key, value]) => document.documentElement.style.setProperty(`--${key}`, value));
  const store = createStore((state = {
    app: { version, prevVersion, dimensions: { width: window.innerWidth, height: window.innerHeight, isSmallScreen: window.innerWidth < 768 } },
    system: { updates: { isPopulated: true, error, items } }
  }) => state, applyMiddleware(() => (next) => (action) => {
    // Fixture supplies a settled API snapshot; still exercise the real connector/navigation.
    return typeof action === 'function' ? undefined : next(action);
  }));
  ReactDOM.render(
    <Provider store={store}>
      <AppUpdatedModalContentConnector onModalClose={() => {
        window.closed = true;
      }}
      />
    </Provider>, document.getElementById('root')
  );
};
window.renderUpdateSettings = (packageUpdateMechanism, initialBranch) => {
  const root = document.getElementById('root');
  ReactDOM.unmountComponentAtNode(root);
  window.branchChanges = [];
  function render(branch) {
    ReactDOM.render(
      <UpdateSettings
        advancedSettings={true}
        isWindows={false}
        packageUpdateMechanism={packageUpdateMechanism}
        settings={{
          branch: { value: branch },
          updateAutomatically: { value: false },
          updateMechanism: { value: packageUpdateMechanism },
          updateScriptPath: { value: '' }
        }}
        onInputChange={({ name, value }) => {
          if (name === 'branch') {
            window.branchChanges.push(value);
            render(value);
          }
        }}
      />,
      root
    );
  }
  render(initialBranch);
};

fetchTranslations().then(() => {
  window.fixtureReady = true;
});

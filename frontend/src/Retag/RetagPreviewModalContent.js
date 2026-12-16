import PropTypes from 'prop-types';
import React, { Component } from 'react';
import Alert from 'Components/Alert';
import CheckInput from 'Components/Form/CheckInput';
import Button from 'Components/Link/Button';
import LoadingIndicator from 'Components/Loading/LoadingIndicator';
import ModalBody from 'Components/Modal/ModalBody';
import ModalContent from 'Components/Modal/ModalContent';
import ModalFooter from 'Components/Modal/ModalFooter';
import ModalHeader from 'Components/Modal/ModalHeader';
import { kinds } from 'Helpers/Props';
import formatDateTime from 'Utilities/Date/formatDateTime';
import formatDurationMinutes from 'Utilities/Date/formatDurationMinutes';
import translate from 'Utilities/String/translate';
import getSelectedIds from 'Utilities/Table/getSelectedIds';
import selectAll from 'Utilities/Table/selectAll';
import toggleSelected from 'Utilities/Table/toggleSelected';
import RetagPreviewRow from './RetagPreviewRow';
import styles from './RetagPreviewModalContent.css';

const skipMessages = {
  durationMismatch: 'RetagPreviewDurationMismatch',
  notInCalibre: 'RetagEbookRequiresCalibre',
  missingCalibreBook: 'RetagMissingCalibreBook',
  libraryUnavailable: 'RetagPreviewBackoff',
  previewFailed: 'RetagPreviewFailed',
  libraryPreviewFailed: 'RetagLibraryPreviewFailed',
  missingRootFolder: 'RetagPreviewMissingRootFolder',
  invalidCalibreSettings: 'RetagPreviewInvalidCalibreSettings',
  rootNotLinkedToCalibre: 'RetagPreviewRootNotLinkedToCalibre'
};

function getValue(allSelected, allUnselected) {
  if (allSelected) {
    return true;
  } else if (allUnselected) {
    return false;
  }

  return null;
}

class RetagPreviewModalContent extends Component {

  //
  // Lifecycle

  constructor(props, context) {
    super(props, context);

    this.state = {
      allSelected: false,
      allUnselected: false,
      lastToggled: null,
      selectedState: {},
      updateCovers: false,
      embedMetadata: false
    };
  }

  //
  // Control

  getSelectedIds = () => {
    const eligible = new Set(this.props.items.filter((item) => !item.skipReason).map((item) => item.bookFileId));
    return getSelectedIds(this.state.selectedState).filter((id) => eligible.has(id));
  };

  //
  // Listeners

  onSelectAllChange = ({ value }) => {
    this.setState(selectAll(this.state.selectedState, value));
  };

  onSelectedChange = ({ id, value, shiftKey = false }) => {
    this.setState((state) => {
      return toggleSelected(state, this.props.items.filter((item) => !item.skipReason), id, value, shiftKey);
    });
  };

  onCheckInputChange = ({ name, value }) => {
    this.setState({ [name]: value });
  };

  onRetagPress = () => {
    this.props.onRetagPress(this.getSelectedIds(), this.state.updateCovers, this.state.embedMetadata);
  };

  //
  // Render

  render() {
    const {
      isFetching,
      isPopulated,
      error,
      items,
      shortDateFormat,
      timeFormat,
      onModalClose
    } = this.props;

    const {
      allSelected,
      allUnselected,
      embedMetadata,
      selectedState
    } = this.state;

    const selectAllValue = getValue(allSelected, allUnselected);
    const eligibleItems = items.filter((item) => !item.skipReason);
    const skippedGroups = Object.values(items.filter((item) => item.skipReason).reduce((groups, item) => {
      const key = JSON.stringify([item.skipReason, item.calibreLibrary, item.rootFolderPath, item.durationMismatch?.editionId]);
      const group = groups[key] || { durationMismatch: item.durationMismatch, key, reason: item.skipReason, library: item.calibreLibrary, rootFolderPath: item.rootFolderPath, retryAfter: item.retryAfter, retryNow: item.retryNow, count: 0 };
      if (item.durationMismatch) {
        group.paths = group.paths || [];
        group.paths.push(item.path);
      }
      group.count++;
      groups[key] = group;
      return groups;
    }, {}));
    const symlinkCount = eligibleItems.filter((item) => item.isFileSymlink && (!item.isCalibreFormat || embedMetadata)).length;

    return (
      <ModalContent onModalClose={onModalClose}>
        <ModalHeader>
          {translate('WriteMetadataTags')}
        </ModalHeader>

        <ModalBody>
          {
            isFetching &&
              <LoadingIndicator />
          }

          {
            !isFetching && error &&
              <div>
                {translate('ErrorLoadingPreviews')}
              </div>
          }

          {
            !isFetching && ((isPopulated && !items.length)) &&
              <div>
                {translate('SuccessMyWorkIsDoneNoFilesToRetag')}
              </div>
          }

          {
            !isFetching && isPopulated && !!items.length &&
              <div>
                {
                  skippedGroups.map((group) => {
                    const key = group.reason === 'libraryUnavailable' && group.retryNow ? 'RetagPreviewRetryNow' : skipMessages[group.reason] || 'RetagPreviewUnknownSkip';
                    const message = translate(key, group.durationMismatch ? {
                      count: group.count,
                      title: group.durationMismatch.title,
                      filesDuration: formatDurationMinutes(group.durationMismatch.filesSeconds / 60),
                      editionDuration: formatDurationMinutes(group.durationMismatch.editionSeconds / 60)
                    } : {
                      ...group, library: translate('RetagCalibreLibrary', { library: group.library }), retryAfter: formatDateTime(group.retryAfter, shortDateFormat, timeFormat)
                    });

                    return (
                      <Alert key={group.key} kind={kinds.WARNING}>
                        {group.paths ? (
                          <details>
                            <summary>{message}</summary>
                            {group.paths.map((path) => <div key={path}>{path}</div>)}
                          </details>
                        ) : message}
                      </Alert>
                    );
                  })
                }
                {
                  symlinkCount > 0 &&
                    <Alert>
                      {translate('RetagPreviewSymlinkWrites', { count: symlinkCount })}
                    </Alert>
                }

                <div className={styles.previews}>
                  {
                    eligibleItems.map((item) => {
                      return (
                        <RetagPreviewRow
                          key={item.bookFileId}
                          id={item.bookFileId}
                          path={item.path}
                          changes={item.changes}
                          isSelected={selectedState[item.bookFileId]}
                          onSelectedChange={this.onSelectedChange}
                        />
                      );
                    })
                  }
                </div>
              </div>
          }
        </ModalBody>

        <ModalFooter>
          {
            isPopulated && !!eligibleItems.length &&
              <CheckInput
                className={styles.selectAllInput}
                containerClassName={styles.selectAllInputContainer}
                name="selectAll"
                value={selectAllValue}
                onChange={this.onSelectAllChange}
              />
          }

          <label className={styles.searchForNewBookLabelContainer}>
            <span className={styles.searchForNewBookLabel}>
              {translate('UpdateCovers')}
            </span>

            <CheckInput
              containerClassName={styles.searchForNewBookContainer}
              className={styles.searchForNewBookInput}
              name="updateCovers"
              value={this.state.updateCovers}
              onChange={this.onCheckInputChange}
            />
          </label>

          <label className={styles.searchForNewBookLabelContainer}>
            <span className={styles.searchForNewBookLabel}>
              {translate('EmbedMetadata')}
            </span>

            <CheckInput
              containerClassName={styles.searchForNewBookContainer}
              className={styles.searchForNewBookInput}
              name="embedMetadata"
              value={this.state.embedMetadata}
              onChange={this.onCheckInputChange}
            />
          </label>

          <Button
            onPress={onModalClose}
          >
            {translate('Cancel')}
          </Button>

          <Button
            kind={kinds.PRIMARY}
            isDisabled={isFetching || !this.getSelectedIds().length}
            onPress={this.onRetagPress}
          >
            {translate('Retag')}
          </Button>
        </ModalFooter>
      </ModalContent>
    );
  }
}

RetagPreviewModalContent.propTypes = {
  shortDateFormat: PropTypes.string.isRequired,
  timeFormat: PropTypes.string.isRequired,
  isFetching: PropTypes.bool.isRequired,
  isPopulated: PropTypes.bool.isRequired,
  error: PropTypes.object,
  items: PropTypes.arrayOf(PropTypes.object).isRequired,
  path: PropTypes.string.isRequired,
  onRetagPress: PropTypes.func.isRequired,
  onModalClose: PropTypes.func.isRequired
};

export default RetagPreviewModalContent;

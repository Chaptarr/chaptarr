import PropTypes from 'prop-types';
import React, { Component } from 'react';
import AuthorNameLink from 'Author/AuthorNameLink';
import { getAuthorStatusDetails } from 'Author/AuthorStatus';
import Icon from 'Components/Icon';
import Button from 'Components/Link/Button';
import LoadingIndicator from 'Components/Loading/LoadingIndicator';
import VirtualTableRowCell from 'Components/Table/Cells/VirtualTableRowCell';
import VirtualTableSelectCell from 'Components/Table/Cells/VirtualTableSelectCell';
import getErrorMessage from 'Utilities/Object/getErrorMessage';
import translate from 'Utilities/String/translate';
import BookshelfBook from './BookshelfBook';
import styles from './BookshelfRow.css';

class BookshelfRow extends Component {

  //
  // Render

  render() {
    const {
      authorId,
      status,
      titleSlug,
      authorName,
      books,
      savingBookIds,
      isBooksLoaded,
      loadError,
      onRetry,
      isSelected,
      onSelectedChange,
      onBookMonitoredPress
    } = this.props;

    const statusDetails = getAuthorStatusDetails(status);

    return (
      <>
        <VirtualTableSelectCell
          className={styles.selectCell}
          id={authorId}
          isSelected={isSelected}
          onSelectedChange={onSelectedChange}
          isDisabled={false}
        />

        <VirtualTableRowCell className={styles.status}>
          <Icon
            className={styles.statusIcon}
            name={statusDetails.icon}
            title={statusDetails.title}
          />
        </VirtualTableRowCell>

        <VirtualTableRowCell className={styles.title}>
          <AuthorNameLink
            titleSlug={titleSlug}
            authorId={authorId}
            authorName={authorName}
          />
        </VirtualTableRowCell>

        <VirtualTableRowCell className={styles.books}>
          {
            !loadError && !isBooksLoaded && !books.length &&
              <LoadingIndicator
                className={styles.booksLoading}
                size={20}
              />
          }

          {
            loadError &&
              <div role="alert">
                {getErrorMessage(loadError, translate('NarratorDetailsUnableToLoadBooks'))}
                <Button onPress={onRetry}>{translate('Retry')}</Button>
              </div>
          }
          {
            books.map((book) => {
              return (
                <BookshelfBook
                  key={book.id}
                  {...book}
                  isSaving={savingBookIds?.has(book.id) ?? false}
                  onBookMonitoredPress={onBookMonitoredPress}
                />
              );
            })
          }
        </VirtualTableRowCell>
      </>
    );
  }
}

BookshelfRow.propTypes = {
  authorId: PropTypes.number.isRequired,
  status: PropTypes.string.isRequired,
  titleSlug: PropTypes.string.isRequired,
  authorName: PropTypes.string.isRequired,
  books: PropTypes.arrayOf(PropTypes.object).isRequired,
  savingBookIds: PropTypes.instanceOf(Set),
  isBooksLoaded: PropTypes.bool.isRequired,
  loadError: PropTypes.object,
  onRetry: PropTypes.func.isRequired,
  isSelected: PropTypes.bool,
  onSelectedChange: PropTypes.func.isRequired,
  onBookMonitoredPress: PropTypes.func.isRequired
};

export default BookshelfRow;

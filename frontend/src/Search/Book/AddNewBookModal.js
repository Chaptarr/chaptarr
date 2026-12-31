import PropTypes from 'prop-types';
import React from 'react';
import Modal from 'Components/Modal/Modal';
import AddNewBookModalContentConnector from './AddNewBookModalContentConnector';

function AddNewBookModal(props) {
  const {
    isOpen,
    focusReturnId,
    focusReturnFallbackId,
    onModalClose,
    ...otherProps
  } = props;

  return (
    <Modal
      isOpen={isOpen}
      returnFocus={!focusReturnId}
      focusReturnId={focusReturnId}
      focusReturnFallbackId={focusReturnFallbackId}
      onModalClose={onModalClose}
    >
      <AddNewBookModalContentConnector
        {...otherProps}
        onModalClose={onModalClose}
      />
    </Modal>
  );
}

AddNewBookModal.propTypes = {
  isOpen: PropTypes.bool.isRequired,
  focusReturnId: PropTypes.string,
  focusReturnFallbackId: PropTypes.string,
  onModalClose: PropTypes.func.isRequired
};

export default AddNewBookModal;

import PropTypes from 'prop-types';
import React from 'react';
import Modal from 'Components/Modal/Modal';
import AddNewAuthorModalContentConnector from './AddNewAuthorModalContentConnector';

function AddNewAuthorModal(props) {
  const {
    isOpen,
    focusReturnId,
    onModalClose,
    ...otherProps
  } = props;

  return (
    <Modal
      isOpen={isOpen}
      returnFocus={!focusReturnId}
      focusReturnId={focusReturnId}
      onModalClose={onModalClose}
    >
      <AddNewAuthorModalContentConnector
        {...otherProps}
        onModalClose={onModalClose}
      />
    </Modal>
  );
}

AddNewAuthorModal.propTypes = {
  isOpen: PropTypes.bool.isRequired,
  focusReturnId: PropTypes.string,
  onModalClose: PropTypes.func.isRequired
};

export default AddNewAuthorModal;

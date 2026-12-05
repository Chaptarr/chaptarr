import PropTypes from 'prop-types';
import React from 'react';
import Modal from 'Components/Modal/Modal';
import AddNewSeriesModalContentConnector from './AddNewSeriesModalContentConnector';

function AddNewSeriesModal(props) {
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
      size="large"
    >
      <AddNewSeriesModalContentConnector
        {...otherProps}
        onModalClose={onModalClose}
      />
    </Modal>
  );
}

AddNewSeriesModal.propTypes = {
  isOpen: PropTypes.bool.isRequired,
  focusReturnId: PropTypes.string,
  onModalClose: PropTypes.func.isRequired
};

export default AddNewSeriesModal;

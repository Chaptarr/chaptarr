import classNames from 'classnames';
import _ from 'lodash';
import PropTypes from 'prop-types';
import React, { Component } from 'react';
import { Manager, Popper, Reference } from 'react-popper';
import Icon from 'Components/Icon';
import Link from 'Components/Link/Link';
import LoadingIndicator from 'Components/Loading/LoadingIndicator';
import Measure from 'Components/Measure';
import Modal from 'Components/Modal/Modal';
import ModalBody from 'Components/Modal/ModalBody';
import Portal from 'Components/Portal';
import Scroller from 'Components/Scroller/Scroller';
import { icons, scrollDirections, sizes } from 'Helpers/Props';
import { isMobile as isMobileUtil } from 'Utilities/browser';
import * as keyCodes from 'Utilities/Constants/keyCodes';
import getUniqueElememtId from 'Utilities/getUniqueElementId';
import FormInputHelpText from './FormInputHelpText';
import HintedSelectInputOption from './HintedSelectInputOption';
import HintedSelectInputSelectedValue from './HintedSelectInputSelectedValue';
import TextInput from './TextInput';
import styles from './EnhancedSelectInput.css';

const MINIMUM_DISTANCE_FROM_EDGE = 10;

function valueIncludes(value, key) {
  return Array.isArray(value) && value.some((selectedValue) => `${selectedValue}` === `${key}`);
}

function getFetchErrorText(error) {
  if (!error) {
    return null;
  }

  const responseJSON = error.responseJSON;

  if (Array.isArray(responseJSON)) {
    const messages = responseJSON
      .map((e) => e?.errorMessage)
      .filter(Boolean);

    return messages.length ? messages.join(' ') : (error.responseText || null);
  }

  if (responseJSON && typeof responseJSON === 'object') {
    return responseJSON.message || responseJSON.error || error.responseText || null;
  }

  return error.responseText || (error.status && error.statusText ? `${error.status} ${error.statusText}` : null);
}

function isArrowKey(keyCode) {
  return keyCode === keyCodes.UP_ARROW || keyCode === keyCodes.DOWN_ARROW;
}

function getSelectedOption(selectedIndex, values) {
  return values[selectedIndex];
}

function isSelectableOption(option) {
  return !!option && !option.isDisabled && !option.isHidden;
}

function findIndex(startingIndex, direction, values) {
  for (let offset = 1; offset <= values.length; offset++) {
    const index = (startingIndex + offset * direction + values.length * 2) % values.length;
    if (isSelectableOption(values[index])) {
      return index;
    }
  }

  return startingIndex;
}

function previousIndex(selectedIndex, values) {
  return findIndex(selectedIndex, -1, values);
}

function nextIndex(selectedIndex, values) {
  return findIndex(selectedIndex, 1, values);
}

function getSelectedIndex(props) {
  const {
    value,
    values
  } = props;

  if (Array.isArray(value)) {
    return values.findIndex((v) => {
      return value.length && valueIncludes(value, v.key);
    });
  }

  return values.findIndex((v) => {
    return v.key === value;
  });
}

function isSelectedItem(index, props) {
  const {
    value,
    values
  } = props;

  if (Array.isArray(value)) {
    return valueIncludes(value, values[index].key);
  }

  return values[index].key === value;
}

function getKey(selectedIndex, values) {
  return values[selectedIndex].key;
}

class EnhancedSelectInput extends Component {

  //
  // Lifecycle

  constructor(props, context) {
    super(props, context);

    this._scheduleUpdate = null;
    this._buttonId = getUniqueElememtId();
    this._optionsId = getUniqueElememtId();

    this.state = {
      isOpen: false,
      selectedIndex: getSelectedIndex(props),
      width: 0,
      isMobile: isMobileUtil()
    };
  }

  componentDidUpdate(prevProps, prevState) {
    if (this._scheduleUpdate) {
      this._scheduleUpdate();
    }

    if (prevProps.value !== this.props.value || prevProps.values !== this.props.values) {
      this.setState({
        selectedIndex: getSelectedIndex(this.props)
      });
    }

    if (this.props['aria-label'] && this.state.isOpen && !this.state.isMobile &&
        (prevState.selectedIndex !== this.state.selectedIndex || !prevState.isOpen)) {
      document.getElementById(this.getOptionId(this.state.selectedIndex))?.scrollIntoView({ block: 'nearest' });
    }
  }

  componentWillUnmount() {
    this._removeListener();
  }

  getOptionId(index) {
    return `${this._optionsId}-option-${index}`;
  }

  //
  // Control

  _addListener() {
    window.addEventListener('click', this.onWindowClick);
  }

  _removeListener() {
    window.removeEventListener('click', this.onWindowClick);
  }

  //
  // Listeners

  onComputeMaxHeight = (data) => {
    const windowHeight = window.innerHeight;

    data.styles.maxHeight = windowHeight - MINIMUM_DISTANCE_FROM_EDGE;

    return data;
  };

  onWindowClick = (event) => {
    const button = document.getElementById(this._buttonId);
    const options = document.getElementById(this._optionsId);

    if (!button || !event.target.isConnected || this.state.isMobile) {
      return;
    }

    if (
      !button.contains(event.target) &&
      options &&
      !options.contains(event.target) &&
      this.state.isOpen
    ) {
      this.setState({ isOpen: false });
      this._removeListener();
    }
  };

  onFocus = () => {
    if (this.state.isOpen) {
      this._removeListener();
      this.setState({ isOpen: false });
    }
  };

  onBlur = () => {
    if (!this.props.isEditable) {
      // Calling setState without this check prevents the click event from being properly handled on Chrome (it is on firefox)
      const origIndex = getSelectedIndex(this.props);

      if (origIndex !== this.state.selectedIndex) {
        this.setState({ selectedIndex: origIndex });
      }
    }
  };

  onKeyDown = (event) => {
    const {
      values
    } = this.props;

    const {
      isOpen,
      selectedIndex
    } = this.state;

    const keyCode = event.keyCode;
    const newState = {};

    if (!isOpen) {
      if (isArrowKey(keyCode)) {
        event.preventDefault();
        newState.isOpen = true;
      }

      if (!isSelectableOption(getSelectedOption(selectedIndex, values))) {
        if (keyCode === keyCodes.UP_ARROW) {
          newState.selectedIndex = previousIndex(0, values);
        } else if (keyCode === keyCodes.DOWN_ARROW) {
          newState.selectedIndex = nextIndex(values.length - 1, values);
        }
      }

      this.setState(newState);
      return;
    }

    if (keyCode === keyCodes.UP_ARROW) {
      event.preventDefault();
      newState.selectedIndex = previousIndex(selectedIndex, values);
    }

    if (keyCode === keyCodes.DOWN_ARROW) {
      event.preventDefault();
      newState.selectedIndex = nextIndex(selectedIndex, values);
    }

    if (keyCode === keyCodes.ENTER || (this.props['aria-label'] && event.key === ' ')) {
      event.preventDefault();
      newState.isOpen = false;
      if (isSelectableOption(getSelectedOption(selectedIndex, values))) {
        this.onSelect(getKey(selectedIndex, values));
      }
    }

    if (keyCode === keyCodes.TAB) {
      newState.isOpen = false;
      if (!this.isNamedCombobox() && isSelectableOption(getSelectedOption(selectedIndex, values))) {
        this.onSelect(getKey(selectedIndex, values));
      }
    }

    if (keyCode === keyCodes.ESCAPE) {
      event.preventDefault();
      event.stopPropagation();
      newState.isOpen = false;
      newState.selectedIndex = getSelectedIndex(this.props);
    }

    if (!_.isEmpty(newState)) {
      this.setState(newState);
    }
  };

  onPress = () => {
    if (this.state.isOpen) {
      this._removeListener();
    } else {
      this._addListener();
    }

    if (!this.state.isOpen && this.props.onOpen) {
      this.props.onOpen();
    }

    this.setState(({ isOpen, selectedIndex }) => ({
      isOpen: !isOpen,
      selectedIndex: !isOpen && this.isNamedCombobox() && !isSelectableOption(getSelectedOption(selectedIndex, this.props.values)) ?
        this.props.values.findIndex(isSelectableOption) :
        selectedIndex
    }));
  };

  isNamedCombobox = () => {
    const { 'aria-label': ariaLabel, value, isEditable } = this.props;

    return !!ariaLabel && !Array.isArray(value) && !isEditable && !this.state.isMobile;
  };

  onSelect = (value) => {
    if (Array.isArray(this.props.value)) {
      let newValue = null;
      const index = this.props.value.findIndex((selectedValue) => `${selectedValue}` === `${value}`);
      if (index === -1) {
        newValue = this.props.values
          .map((v) => v.key)
          .filter((v) => (`${v}` === `${value}`) || valueIncludes(this.props.value, v));
      } else {
        newValue = [...this.props.value];
        newValue.splice(index, 1);
      }
      this.props.onChange({
        name: this.props.name,
        value: newValue
      });
    } else {
      this.setState({ isOpen: false });

      this.props.onChange({
        name: this.props.name,
        value
      });
    }
  };

  onMeasure = ({ width }) => {
    this.setState({ width });
  };

  onOptionsModalClose = () => {
    this.setState({ isOpen: false });
  };

  //
  // Render

  render() {
    const {
      className,
      disabledClassName,
      'aria-label': ariaLabel,
      name,
      value,
      values,
      isDisabled,
      isEditable,
      isFetching,
      fetchError,
      hasError,
      hasWarning,
      valueOptions,
      selectedValueOptions,
      selectedValueComponent: SelectedValueComponent,
      optionComponent: OptionComponent,
      onChange
    } = this.props;

    const {
      selectedIndex,
      width,
      isOpen,
      isMobile
    } = this.state;

    const isMultiSelect = Array.isArray(value);
    const isNamedCombobox = this.isNamedCombobox();
    const dialog = isNamedCombobox && isOpen ?
      document.getElementById(this._buttonId)?.closest('[role="dialog"]') : undefined;
    const selectedOption = getSelectedOption(selectedIndex, values);
    const displayedOption = isNamedCombobox ?
      getSelectedOption(getSelectedIndex(this.props), values) :
      selectedOption;
    const selectedOptionProps = displayedOption ? { ...displayedOption } : {};
    let selectedValue = value;

    if (!values.length) {
      selectedValue = isMultiSelect ? [] : '';
    }

    const selectedOptionValue = selectedOptionProps.value;
    delete selectedOptionProps.value;

    const displayValue = isMultiSelect ?
      selectedValue :
      (selectedOptionValue ?? selectedValue);

    const fetchErrorText = isFetching ? null : getFetchErrorText(fetchError);

    return (
      <div>
        <Manager>
          <Reference>
            {({ ref }) => (
              <div
                ref={ref}
                id={this._buttonId}
              >
                <Measure
                  whitelist={['width']}
                  onMeasure={this.onMeasure}
                >
                  {
                    isEditable ?
                      <div
                        className={styles.editableContainer}
                      >
                        <TextInput
                          className={className}
                          name={name}
                          value={value}
                          readOnly={isDisabled}
                          hasError={hasError}
                          hasWarning={hasWarning}
                          onFocus={this.onFocus}
                          onBlur={this.onBlur}
                          onChange={onChange}
                        />
                        <Link
                          className={classNames(
                            styles.dropdownArrowContainerEditable,
                            isDisabled ?
                              styles.dropdownArrowContainerDisabled :
                              styles.dropdownArrowContainer)
                          }
                          onPress={this.onPress}
                        >
                          {
                            isFetching ?
                              <LoadingIndicator
                                className={styles.loading}
                                size={20}
                              /> :
                              null
                          }

                          {
                            isFetching ?
                              null :
                              <Icon
                                name={icons.CARET_DOWN}
                              />
                          }
                        </Link>
                      </div> :
                      <Link
                        className={classNames(
                          className,
                          hasError && styles.hasError,
                          hasWarning && styles.hasWarning,
                          isDisabled && disabledClassName
                        )}
                        isDisabled={isDisabled}
                        aria-label={ariaLabel}
                        role={isNamedCombobox ? 'combobox' : undefined}
                        aria-expanded={isNamedCombobox ? isOpen : undefined}
                        aria-controls={isNamedCombobox && isOpen ? this._optionsId : undefined}
                        aria-activedescendant={isNamedCombobox && isOpen && isSelectableOption(selectedOption) ? this.getOptionId(selectedIndex) : undefined}
                        onBlur={this.onBlur}
                        onKeyDown={this.onKeyDown}
                        onPress={this.onPress}
                      >
                        <SelectedValueComponent
                          {...selectedValueOptions}
                          {...selectedOptionProps}
                          value={displayValue}
                          values={values}
                          isDisabled={isDisabled}
                          isMultiSelect={isMultiSelect}
                        >
                          {selectedOptionValue ?? null}
                        </SelectedValueComponent>

                        <div
                          className={isDisabled ?
                            styles.dropdownArrowContainerDisabled :
                            styles.dropdownArrowContainer
                          }
                        >

                          {
                            isFetching ?
                              <LoadingIndicator
                                className={styles.loading}
                                size={20}
                              /> :
                              null
                          }

                          {
                            isFetching ?
                              null :
                              <Icon
                                name={icons.CARET_DOWN}
                              />
                          }
                        </div>
                      </Link>
                  }
                </Measure>
              </div>
            )}
          </Reference>
          <Portal target={dialog || undefined}>
            <Popper
              placement="bottom-start"
              modifiers={{
                computeMaxHeight: {
                  order: 851,
                  enabled: true,
                  fn: this.onComputeMaxHeight
                },
                preventOverflow: {
                  enabled: true,
                  boundariesElement: 'viewport'
                }
              }}
            >
              {({ ref, style, scheduleUpdate }) => {
                this._scheduleUpdate = scheduleUpdate;

                return (
                  <div
                    ref={ref}
                    id={this._optionsId}
                    role={isNamedCombobox && isOpen ? 'listbox' : undefined}
                    aria-label={isNamedCombobox && isOpen ? ariaLabel : undefined}
                    className={styles.optionsContainer}
                    style={{
                      ...style,
                      minWidth: width
                    }}
                  >
                    {
                      isOpen && !isMobile ?
                        <Scroller
                          className={styles.options}
                          autoFocus={false}
                          style={{
                            maxHeight: style.maxHeight
                          }}
                        >
                          {
                            values.map((v, index) => {
                              const hasParent = v.parentKey !== undefined;
                              const depth = hasParent ? 1 : 0;
                              const parentSelected = hasParent && valueIncludes(value, v.parentKey);
                              return (
                                <OptionComponent
                                  key={v.key}
                                  id={v.key}
                                  depth={depth}
                                  isSelected={isSelectedItem(index, this.props)}
                                  isDisabled={parentSelected}
                                  isMultiSelect={isMultiSelect}
                                  {...valueOptions}
                                  {...v}
                                  listboxOptionId={isNamedCombobox ? this.getOptionId(index) : undefined}
                                  isActiveOption={isNamedCombobox ? selectedIndex === index : undefined}
                                  isMobile={false}
                                  onSelect={this.onSelect}
                                >
                                  {v.value}
                                </OptionComponent>
                              );
                            })
                          }
                        </Scroller> :
                        null
                    }
                  </div>
                );
              }
              }
            </Popper>
          </Portal>
        </Manager>

        {
          fetchErrorText ?
            <FormInputHelpText
              text={fetchErrorText}
              isError={true}
            /> :
            null
        }

        {
          isMobile ?
            <Modal
              className={styles.optionsModal}
              size={sizes.EXTRA_SMALL}
              isOpen={isOpen}
              onModalClose={this.onOptionsModalClose}
            >
              <ModalBody
                className={styles.optionsModalBody}
                innerClassName={styles.optionsInnerModalBody}
                scrollDirection={scrollDirections.NONE}
              >
                <Scroller className={styles.optionsModalScroller}>
                  <div className={styles.mobileCloseButtonContainer}>
                    <Link
                      className={styles.mobileCloseButton}
                      onPress={this.onOptionsModalClose}
                    >
                      <Icon
                        name={icons.CLOSE}
                        size={18}
                      />
                    </Link>
                  </div>

                  {
                    values.map((v, index) => {
                      const hasParent = v.parentKey !== undefined;
                      const depth = hasParent ? 1 : 0;
                      const parentSelected = hasParent && valueIncludes(value, v.parentKey);
                      return (
                        <OptionComponent
                          key={v.key}
                          id={v.key}
                          depth={depth}
                          isSelected={isSelectedItem(index, this.props)}
                          isMultiSelect={isMultiSelect}
                          isDisabled={parentSelected}
                          {...valueOptions}
                          {...v}
                          isMobile={true}
                          onSelect={this.onSelect}
                        >
                          {v.value}
                        </OptionComponent>
                      );
                    })
                  }
                </Scroller>
              </ModalBody>
            </Modal> :
            null
        }
      </div>
    );
  }
}

EnhancedSelectInput.propTypes = {
  className: PropTypes.string,
  disabledClassName: PropTypes.string,
  name: PropTypes.string.isRequired,
  value: PropTypes.oneOfType([PropTypes.string, PropTypes.number, PropTypes.arrayOf(PropTypes.string), PropTypes.arrayOf(PropTypes.number)]).isRequired,
  values: PropTypes.arrayOf(PropTypes.object).isRequired,
  isDisabled: PropTypes.bool.isRequired,
  isFetching: PropTypes.bool.isRequired,
  fetchError: PropTypes.object,
  isEditable: PropTypes.bool.isRequired,
  hasError: PropTypes.bool,
  hasWarning: PropTypes.bool,
  valueOptions: PropTypes.object.isRequired,
  selectedValueOptions: PropTypes.object.isRequired,
  selectedValueComponent: PropTypes.oneOfType([PropTypes.string, PropTypes.func]).isRequired,
  optionComponent: PropTypes.elementType,
  onOpen: PropTypes.func,
  'aria-label': PropTypes.string,
  onChange: PropTypes.func.isRequired
};

EnhancedSelectInput.defaultProps = {
  className: styles.enhancedSelect,
  disabledClassName: styles.isDisabled,
  isDisabled: false,
  isFetching: false,
  isEditable: false,
  valueOptions: {},
  selectedValueOptions: {},
  selectedValueComponent: HintedSelectInputSelectedValue,
  optionComponent: HintedSelectInputOption
};

export default EnhancedSelectInput;

import PropTypes from 'prop-types';
import React from 'react';
import translate from 'Utilities/String/translate';
import SegmentedToggle from './SegmentedToggle';
import styles from './MediaTypeToggle.css';

function MediaTypeToggle(props) {
  const {
    selectedMediaType,
    onMediaTypeChange,
    hasAudiobookRootFolder = true,
    hasEbookRootFolder = true,
    includeBoth = false,
    bothAccessibleLabel,
    className,
    children
  } = props;

  const audiobookDisabled = !hasAudiobookRootFolder;
  const ebookDisabled = !hasEbookRootFolder;
  const bothDisabled = includeBoth && (audiobookDisabled || ebookDisabled);

  const effectiveMediaType = (!includeBoth && selectedMediaType === 'both') ?
    'audiobook' :
    selectedMediaType;

  const options = [
    {
      key: 'audiobook',
      label: 'Audiobooks',
      icon: <span className={styles.icon} aria-hidden={true}>🎧</span>,
      isDisabled: audiobookDisabled
    },
    includeBoth ? {
      key: 'both',
      label: 'Both',
      ariaLabel: bothAccessibleLabel,
      icon: null,
      isDisabled: bothDisabled
    } : null,
    {
      key: 'ebook',
      label: 'eBooks',
      icon: <span className={styles.icon} aria-hidden={true}>📖</span>,
      isDisabled: ebookDisabled
    }
  ].filter(Boolean);

  return (
    <div className={`${styles.toggleContainer} ${className || ''}`}>
      <SegmentedToggle
        ariaLabel={translate('AddItemMediaFormat')}
        value={effectiveMediaType}
        options={options}
        onChange={onMediaTypeChange}
      />
      {children}
    </div>
  );
}

MediaTypeToggle.propTypes = {
  selectedMediaType: PropTypes.oneOf(['', 'audiobook', 'ebook', 'both']).isRequired,
  onMediaTypeChange: PropTypes.func.isRequired,
  hasAudiobookRootFolder: PropTypes.bool,
  hasEbookRootFolder: PropTypes.bool,
  includeBoth: PropTypes.bool,
  bothAccessibleLabel: PropTypes.string,
  className: PropTypes.string,
  children: PropTypes.node
};

export default MediaTypeToggle;

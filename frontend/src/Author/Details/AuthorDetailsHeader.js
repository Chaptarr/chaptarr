import PropTypes from 'prop-types';
import React, { Component } from 'react';
import TextTruncate from 'react-text-truncate';
import { findImage, getCoverImageUrl } from 'Author/AuthorImage';
import AuthorPoster from 'Author/AuthorPoster';
import { getAuthorStatusDetails } from 'Author/AuthorStatus';
import HeartRating from 'Components/HeartRating';
import Icon from 'Components/Icon';
import Label from 'Components/Label';
import Marquee from 'Components/Marquee';
import Measure from 'Components/Measure';
import MonitorToggleButton from 'Components/MonitorToggleButton';
import Popover from 'Components/Tooltip/Popover';
import Tooltip from 'Components/Tooltip/Tooltip';
import { icons, kinds, sizes, tooltipPositions } from 'Helpers/Props';
import QualityProfileName from 'Settings/Profiles/Quality/QualityProfileName';
import fonts from 'Styles/Variables/fonts';
import formatDate from 'Utilities/Date/formatDate';
import formatBytes from 'Utilities/Number/formatBytes';
import stripHtml from 'Utilities/String/stripHtml';
import translate from 'Utilities/String/translate';
import AuthorAlternateTitles from './AuthorAlternateTitles';
import AuthorDetailsLinks from './AuthorDetailsLinks';
import AuthorInitialScanStatus from './AuthorInitialScanStatus';
import AuthorTagsConnector from './AuthorTagsConnector';
import styles from './AuthorDetailsHeader.css';

const defaultFontSize = parseInt(fonts.defaultFontSize);
const lineHeight = parseFloat(fonts.lineHeight);

class AuthorDetailsHeader extends Component {

  //
  // Lifecyle

  constructor(props) {
    super(props);

    this._isMounted = false;
    this.state = {
      overviewHeight: 0
    };
  }

  componentDidMount() {
    this._isMounted = true;
  }

  componentWillUnmount() {
    this._isMounted = false;
  }

  //
  // Listeners

  onOverviewMeasure = ({ height }) => {
    if (this._isMounted) {
      this.setState({ overviewHeight: height });
    }
  };

  onPhotoChange = (authorId, imageUrl, photoId) => {
    // Photo selection is now handled by localStorage in AuthorPoster component
    // This handler is no longer needed but kept for backward compatibility
    console.log('Photo changed for author', authorId, 'to URL:', imageUrl, 'Photo ID:', photoId);

    if (this.props.onPhotoChange) {
      this.props.onPhotoChange(authorId, imageUrl, photoId);
    }
  };

  //
  // Render

  render() {
    const {
      id,
      foreignAuthorId,
      width,
      authorName,
      ratings,
      audiobookRootFolderPath,
      ebookRootFolderPath,
      audiobookFolder,
      ebookFolder,
      statistics,
      qualityProfileId,
      monitored,
      status,
      metadataLastChanged,
      shortDateFormat,
      overview,
      links,
      images,
      alternateTitles,
      tags,
      isSaving,
      isSmallScreen,
      selectedPosterHash,
      selectedMediaType = 'audiobook',
      isMonitorToggleDisabled,
      onMonitorTogglePress
    } = this.props;

    const {
      bookFileCount,
      sizeOnDisk
    } = statistics;

    const {
      overviewHeight
    } = this.state;

    const statusDetails = getAuthorStatusDetails(status);

    const fanartUrl = getCoverImageUrl(findImage(images, 'fanart'), 'fanart', width || window.innerWidth);

    let bookFilesCountMessage = translate('BookFilesCountMessage');

    if (bookFileCount === 1) {
      bookFilesCountMessage = '1 book file';
    } else if (bookFileCount > 1) {
      bookFilesCountMessage = `${bookFileCount} book files`;
    }

    return (
      <div className={styles.header} style={{ width }} >
        <div
          className={styles.backdrop}
          style={
            fanartUrl ?
              { backgroundImage: `url(${fanartUrl})` } :
              null
          }
        >
          <div className={styles.backdropOverlay} />
        </div>

        <div className={styles.headerContent}>
          <AuthorPoster
            className={styles.poster}
            images={images}
            authorId={id}
            foreignAuthorId={foreignAuthorId}
            selectedPosterHash={selectedPosterHash}
            size={250}
            lazy={false}
            showArrowsOnHover={true}
            onPhotoChange={this.onPhotoChange}
          />

          <div className={styles.info}>
            <div className={styles.titleRow}>
              <div className={styles.titleContainer}>
                <div className={styles.toggleMonitoredContainer}>
                  <MonitorToggleButton
                    className={styles.monitorToggleButton}
                    monitored={monitored}
                    isDisabled={isMonitorToggleDisabled}
                    disabledTooltip={isMonitorToggleDisabled ? `No ${selectedMediaType} root folder configured for this author` : undefined}
                    isSaving={isSaving}
                    size={isSmallScreen ? 30: 40}
                    onPress={onMonitorTogglePress}
                  />
                </div>

                <div className={styles.title}>
                  <Marquee text={authorName} />
                </div>

                {
                  !!alternateTitles.length &&
                    <div className={styles.alternateTitlesIconContainer}>
                      <Popover
                        anchor={
                          <Icon
                            name={icons.ALTERNATE_TITLES}
                            size={20}
                          />
                        }
                        title={translate('AlternateSpellings')}
                        body={<AuthorAlternateTitles alternateTitles={alternateTitles} />}
                        position={tooltipPositions.BOTTOM}
                      />
                    </div>
                }
              </div>
            </div>

            <div className={styles.details}>
              <HeartRating
                rating={ratings.value}
                iconSize={20}
              />
              <span className={styles.metadataDate}>
                {translate('MetadataLastChanged', {
                  date: metadataLastChanged ? formatDate(metadataLastChanged, shortDateFormat ?? 'll') : translate('NotAvailable')
                })}
              </span>
            </div>

            <div className={styles.detailsLabels}>
              {
                selectedMediaType === 'audiobook' && (audiobookFolder || audiobookRootFolderPath) &&
                  <Label
                    className={styles.detailsLabel}
                    title={`Audiobook: ${audiobookFolder || audiobookRootFolderPath}`}
                    size={sizes.LARGE}
                  >
                    <Icon
                      name={icons.TRACK_FILE}
                      size={17}
                    />

                    <span className={styles.path}>
                      {audiobookFolder || audiobookRootFolderPath}
                    </span>
                  </Label>
              }

              {
                selectedMediaType === 'ebook' && (ebookFolder || ebookRootFolderPath) &&
                  <Label
                    className={styles.detailsLabel}
                    title={`Ebook: ${ebookFolder || ebookRootFolderPath}`}
                    size={sizes.LARGE}
                  >
                    <Icon
                      name={icons.BOOK}
                      size={17}
                    />

                    <span className={styles.path}>
                      {ebookFolder || ebookRootFolderPath}
                    </span>
                  </Label>
              }

              <Label
                className={styles.detailsLabel}
                title={bookFilesCountMessage}
                size={sizes.LARGE}
              >
                <Icon
                  name={icons.DRIVE}
                  size={17}
                />

                <span className={styles.sizeOnDisk}>
                  {
                    formatBytes(sizeOnDisk || 0)
                  }
                </span>
              </Label>

              <Label
                className={styles.detailsLabel}
                title={translate('QualityProfile')}
                size={sizes.LARGE}
              >
                <Icon
                  name={icons.PROFILE}
                  size={17}
                />

                <span className={styles.qualityProfileName}>
                  {
                    <QualityProfileName
                      qualityProfileId={qualityProfileId}
                    />
                  }
                </span>
              </Label>

              <Label
                className={styles.detailsLabel}
                size={sizes.LARGE}
              >
                <Icon
                  name={monitored ? icons.MONITORED : icons.UNMONITORED}
                  size={17}
                />

                <span className={styles.qualityProfileName}>
                  {translate(monitored ? 'Monitored' : 'Unmonitored')}
                </span>
              </Label>

              <Label
                className={styles.detailsLabel}
                title={statusDetails.message}
                size={sizes.LARGE}
              >
                <Icon
                  name={statusDetails.icon}
                  size={17}
                />

                <span className={styles.qualityProfileName}>
                  {statusDetails.title}
                </span>
              </Label>

              <Tooltip
                anchor={
                  <Label
                    className={styles.detailsLabel}
                    size={sizes.LARGE}
                  >
                    <Icon
                      name={icons.EXTERNAL_LINK}
                      size={17}
                    />

                    <span className={styles.links}>
                      {translate('Links')}
                    </span>
                  </Label>
                }
                tooltip={
                  <AuthorDetailsLinks
                    links={links}
                  />
                }
                kind={kinds.INVERSE}
                position={tooltipPositions.BOTTOM}
              />

              {
                !!tags.length &&
                  <Tooltip
                    anchor={
                      <Label
                        className={styles.detailsLabel}
                        size={sizes.LARGE}
                      >
                        <Icon
                          name={icons.TAGS}
                          size={17}
                        />

                        <span className={styles.tags}>
                          {translate('Tags')}
                        </span>
                      </Label>
                    }
                    tooltip={<AuthorTagsConnector authorId={id} />}
                    kind={kinds.INVERSE}
                    position={tooltipPositions.BOTTOM}
                  />

              }
            </div>
            {this.props.initialScanPaths?.length > 0 && <AuthorInitialScanStatus authorId={id} paths={this.props.initialScanPaths} />}
            <Measure
              onMeasure={this.onOverviewMeasure}
              className={styles.overview}
            >
              <TextTruncate
                line={Math.floor(overviewHeight / (defaultFontSize * lineHeight))}
                text={overview ? stripHtml(overview) : ''}
              />
            </Measure>
          </div>
        </div>
      </div>
    );
  }
}

AuthorDetailsHeader.propTypes = {
  id: PropTypes.number.isRequired,
  foreignAuthorId: PropTypes.string,
  width: PropTypes.number,
  authorName: PropTypes.string.isRequired,
  ratings: PropTypes.object.isRequired,
  audiobookRootFolderPath: PropTypes.string,
  ebookRootFolderPath: PropTypes.string,
  audiobookFolder: PropTypes.string,
  ebookFolder: PropTypes.string,
  statistics: PropTypes.object.isRequired,
  qualityProfileId: PropTypes.number,
  audiobookQualityProfileId: PropTypes.number,
  ebookQualityProfileId: PropTypes.number,
  monitored: PropTypes.bool.isRequired,
  status: PropTypes.string.isRequired,
  metadataLastChanged: PropTypes.string,
  shortDateFormat: PropTypes.string,
  overview: PropTypes.string,
  initialScanPaths: PropTypes.arrayOf(PropTypes.string),
  links: PropTypes.arrayOf(PropTypes.object).isRequired,
  images: PropTypes.arrayOf(PropTypes.object).isRequired,
  alternateTitles: PropTypes.arrayOf(PropTypes.string).isRequired,
  tags: PropTypes.arrayOf(PropTypes.number).isRequired,
  isSaving: PropTypes.bool.isRequired,
  isSmallScreen: PropTypes.bool.isRequired,
  selectedPosterHash: PropTypes.string,
  selectedMediaType: PropTypes.string,
  isMonitorToggleDisabled: PropTypes.bool,
  onMonitorTogglePress: PropTypes.func.isRequired,
  onPhotoChange: PropTypes.func
};

export default AuthorDetailsHeader;

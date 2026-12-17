import React, { useEffect, useRef } from 'react';
import { useLocation } from 'react-router-dom';
import FieldSet from 'Components/FieldSet';
import Link from 'Components/Link/Link';
import translate from 'Utilities/String/translate';
import styles from '../styles.css';

// Primer Octicons heart-16, MIT, see Content/Images/octicons-LICENSE.txt.
const heartPath = 'm8 14.25.345.666a.75.75 0 0 1-.69 0l-.008-.004-.018-.01a7.152 7.152 0 0 1-.31-.17 22.055 22.055 0 0 1-3.434-2.414C2.045 10.731 0 8.35 0 5.5 0 2.836 2.086 1 4.25 1 5.797 1 7.153 1.802 8 3.02 8.847 1.802 10.203 1 11.75 1 13.914 1 16 2.836 16 5.5c0 2.85-2.045 5.231-3.885 6.818a22.066 22.066 0 0 1-3.744 2.584l-.018.01-.006.003h-.002ZM4.25 2.5c-1.336 0-2.75 1.164-2.75 3 0 2.15 1.58 4.144 3.365 5.682A20.58 20.58 0 0 0 8 13.393a20.58 20.58 0 0 0 3.135-2.211C12.92 9.644 14.5 7.65 14.5 5.5c0-1.836-1.414-3-2.75-3-1.373 0-2.609.986-3.029 2.456a.749.749 0 0 1-1.442 0C6.859 3.486 5.623 2.5 4.25 2.5Z';

function Donations() {
  const location = useLocation();
  const section = useRef(null);

  useEffect(() => {
    if (location.hash === '#donations') {
      section.current?.scrollIntoView({ block: 'nearest' });
    }
  }, [location]);

  return (
    <FieldSet legend={translate('DonationsLegend')}>
      <div ref={section} id="donations">
        <p className={styles.donationText}>{translate('DonationsIntro')}</p>

        <div className={styles.donationButtons}>
          <Link
            className={styles.sponsorButton}
            to="https://github.com/sponsors/Chaptarr"
            title={translate('DonationsGitHubSponsorsTitle')}
          >
            <svg
              aria-hidden="true"
              width="16"
              height="16"
              viewBox="0 0 16 16"
              fill="currentColor"
            >
              <path d={heartPath} fillRule="evenodd" />
            </svg>
            <span>{translate('DonationsGitHubSponsorsLabel')}</span>
          </Link>

          <Link to="https://ko-fi.com/chaptarr" title={translate('DonationsKofiTitle')}>
            <img
              src={`${window.Chaptarr.urlBase}/Content/Images/kofi-button.png`}
              alt={translate('DonationsKofiLabel')}
            />
          </Link>
        </div>
      </div>
    </FieldSet>
  );
}

export default Donations;

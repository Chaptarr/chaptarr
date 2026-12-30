import translate from 'Utilities/String/translate';

function formatAge(age, ageHours, ageMinutes) {
  age = Math.round(age);
  ageHours = parseFloat(ageHours);
  ageMinutes = ageMinutes && parseFloat(ageMinutes);

  if (age < 2 && ageHours) {
    if (ageHours < 2 && !!ageMinutes) {
      const minutes = Math.round(ageMinutes);

      return `${minutes} ${minutes === 1 ? translate('FormatAgeMinute') : translate('FormatAgeMinutes')}`;
    }

    return `${ageHours.toFixed(1)} ${ageHours === 1 ? translate('FormatAgeHour') : translate('FormatAgeHours')}`;
  }

  return `${age} ${age === 1 ? translate('FormatAgeDay') : translate('FormatAgeDays')}`;
}

export default formatAge;

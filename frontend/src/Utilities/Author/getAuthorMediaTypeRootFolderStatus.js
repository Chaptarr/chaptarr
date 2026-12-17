import { coerceFolderType, FolderType } from 'Helpers/Props/folderTypes';

export function supportsAuthorMediaType(rootFolders, path, mediaType) {
  const root = rootFolders.find((folder) => folder.path === path);
  const type = coerceFolderType(root?.folderType);
  return !!path && !!root && (type === FolderType.Mixed ||
    type === (mediaType === 'ebook' ? FolderType.Ebook : FolderType.Audiobook));
}

function isNonEmptyString(value) {
  return typeof value === 'string' && value.trim().length > 0;
}

function normalizeMediaType(mediaType) {
  return (mediaType || '').toString().toLowerCase() === 'ebook' ? 'ebook' : 'audiobook';
}

export default function getAuthorMediaTypeRootFolderStatus(author, mediaType) {
  const normalizedMediaType = normalizeMediaType(mediaType);

  if (!author) {
    return {
      mediaType: normalizedMediaType,
      isConfigured: false,
      isDataLoading: false,
      hasRootFolder: false
    };
  }

  const audiobookConfigured = isNonEmptyString(author.audiobookRootFolderPath) || isNonEmptyString(author.audiobookFolder);
  const ebookConfigured = isNonEmptyString(author.ebookRootFolderPath) || isNonEmptyString(author.ebookFolder);

  const isConfigured = normalizedMediaType === 'audiobook' ? audiobookConfigured : ebookConfigured;

  const isDataLoading = normalizedMediaType === 'audiobook' ?
    Boolean(author.audiobookQualityProfileId && author.audiobookRootFolderPath === undefined && author.audiobookFolder === undefined) :
    Boolean(author.ebookQualityProfileId && author.ebookRootFolderPath === undefined && author.ebookFolder === undefined);

  return {
    mediaType: normalizedMediaType,
    isConfigured,
    isDataLoading,
    // Treat "loading" as "configured" for UI gating to avoid flicker / false-negative errors.
    hasRootFolder: isDataLoading ? true : isConfigured
  };
}

export function filterAuthorsByMediaType(authors, mediaType) {
  return authors.filter((author) => {
    if (mediaType === 'audiobook' || mediaType === 'ebook') {
      return getAuthorMediaTypeRootFolderStatus(author, mediaType).hasRootFolder;
    }

    return getAuthorMediaTypeRootFolderStatus(author, 'audiobook').hasRootFolder ||
      getAuthorMediaTypeRootFolderStatus(author, 'ebook').hasRootFolder;
  });
}

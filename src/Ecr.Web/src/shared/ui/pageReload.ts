/**
 * Саме перезавантаження — через об'єкт, щоб тест міг його підмінити (`window.location.reload` у jsdom не
 * підмінюється: властивість `location` незмінна).
 */
export const pageReload = { run: (): void => window.location.reload() };

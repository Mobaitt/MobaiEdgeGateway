import request from './request'

/** Returns compile-time registered southbound drivers and their configuration schemas. */
export const getDrivers = () => request.get('/drivers')

/* ============================================================
   StellarNet Spectrometer API Header File
   ============================================================

   This is the public header file for the StellarNet Spectrometer
   Dynamic Link Library.

   PURPOSE:
   This DLL provides a complete interface for controlling StellarNet
   spectrometers and acquiring spectral data. It allows users to:

   - Discover and connect to spectrometer devices via USB
   - Configure acquisition settings (integration time, averaging,
     smoothing, timing mode, temperature compensation, etc.)
   - Acquire raw spectral data (wavelength and intensity arrays)
   - Perform high-speed burst acquisition modes (when supported by hardware)
   - Apply radiometric and analytical transformations such as:
     Scope, Transmission, Absorbance, Watts, Lumens, and PAR

   DESIGN OVERVIEW:
   The API is designed to be flexible and lightweight so it can be
   used across multiple programming environments including:
   C/C++, Python, LabVIEW, Excel VBA and other languages that 
   support calling external dynamic libraries.

   Because different programming environments vary in complexity and
   abstraction level, multiple API functions may exist for similar
   tasks. Users are encouraged to select the most appropriate function
   depending on their platform and application needs.

   AUTHOR:                  StellarNet Inc.
   DATE:                    2026-05-12
   SUPPORT / FEEDBACK:      software@stellarnet.us

   ============================================================ */

#ifndef STELLARNET_API_H
#define STELLARNET_API_H

#ifdef __cplusplus
extern "C" {
#endif

#include <stdint.h>
#include <stddef.h>

/* ===================== Export Macro ===================== */
/* ===================== Export Macro ===================== */
#if defined(_WIN32) || defined(_WIN64)

    #define DLL_IMPORT __declspec(dllimport)
    #define DLL_EXPORT_ATTR __declspec(dllexport)

    /* 64-bit Windows ignores __stdcall; 32-bit requires it for many callers */
    #ifdef _WIN64
        #define DLL_CALL
    #else
        #define DLL_CALL __stdcall
    #endif

#else

    /* Linux/macOS/Raspberry Pi */
    #define DLL_IMPORT
    #define DLL_EXPORT_ATTR __attribute__((visibility("default")))
    #define DLL_CALL

#endif

/* Combine them into a single macro for your functions */
#ifdef STELLARNET_EXPORTS
    #define DLL_EXPORT DLL_EXPORT_ATTR DLL_CALL
#else
    #define DLL_EXPORT DLL_IMPORT DLL_CALL
#endif

/* ===================== Error Codes ===================== */
/*
   All functions return DevError codes where applicable.
*/
typedef enum {
    DEV_SUCCESS           = 0,   // Operation succeeded
    DEV_ERROR_NULL        = -1,  // Invalid or null device handle
    DEV_ERROR_INVALID_ARG = -2,  // Invalid argument or parameter
    DEV_ERROR_TIMEOUT     = -3,  // USB communication timeout
    DEV_ERROR_USB         = -4,  // USB communication or feature failure
    DEV_ERROR_ALLOC       = -5,  // Memory allocation failure
    DEV_ERROR_EEPROM      = -6,  // EEPROM read/write failure
    DEV_ERROR_RANGE       = -7,  // Parameter out of valid range
    DEV_ERROR_UNSUPPORTED = -8,  // Feature not supported by device
    DEV_ERROR_UNKNOWN     = -9,  // Unknown internal error
    DEV_ERROR_CALFILE     = -10, // Calibration file error
    DEV_ERROR_GAIN_TABLE  = -11, // Gain table processing failure
    DEV_ERROR_NOT_FOUND   = -12,  // Device not found
    DEV_ERROR_CSF_NOT_FOUND = -13,
    DEV_ERROR_BUFFER_TOO_SMALL = -14
} DevError;


/* ===================== Opaque Device Handle ===================== */
/*
   Device handle is internal and must only be accessed via API functions.
*/
typedef void* StellarNetDeviceHandle;


/* ===================== Device Management & Discovery ===================== */

/*
   Description:
       Opens and initializes a spectrometer device for a selected channel.
       The device handle returned should be used for all subsequent operations.
       Call once per device at startup; reuse the handle until closing the device.

   Parameters:
       channel (uint8_t) - Zero-based index of the spectrometer device.
                           Example: 0 = first device, 1 = second device.

   Returns:
       void* : Device handle if successful, or NULL if the device could not be opened.
*/
DLL_EXPORT void* get_device(uint8_t channel);


/*
   Description:
      Opens and initializes a spectrometer device and loads wavelength calibration.
      This function only needs to be called once per channel during application
      startup. It is typically used when wavelength data is required immediately
      after initialization. The device handle should be reused for all operations
      until the device is closed.

   Parameters:
      channel (uint8_t) - Device index (0-based).

      wavelength_buffer (double*) - Pre-allocated buffer (size = pixel count) used to store
                                    wavelength calibration values immediately after opening.

   Returns:
      Device handle or NULL on failure
*/
DLL_EXPORT void* get_device_with_wavelength(uint8_t channel, double* wavelength_buffer);

/*
   Description:
      Retrieves all connected device handles.

   Parameters:
      device_count (int*) - Output variable returning number of detected devices.

      devs (uintptr_t*) - Pre-allocated array where device handles are stored.
                           Each entry represents a connected spectrometer.

   Returns:
   DevError
*/
DLL_EXPORT int get_all_devices(int* device_count, uintptr_t* devs);

/*
   Description:
       Returns total number of connected devices.

   Returns:
       int : Device count.
*/
DLL_EXPORT int total_device_count();

/*
   Description:
       Checks if the device is connected and responsive.

   Parameters:
       dev (void*) - Device handle.

   Returns:
       DevError
*/
DLL_EXPORT int is_device_connected(void *dev);

/*
   Description:
      Closes the spectrometer device and releases all allocated resources.
      This function should only be called once when all acquisition and processing
      tasks are completed. After calling this function, the device handle becomes
      invalid and must not be used again.

   Parameters:
      dev (void*) - Device handle

   Returns:
      DevError
*/
DLL_EXPORT int close_device(void *dev);

/*
   Description:
      Shuts down USB communications. Call this function at the end of your application to safely
      release USB resources and leave devices in a consistent state. Not calling it may
      cause memory leaks, device lockups, or prevent other programs from accessing the
      USB device until the OS cleans up.

   Returns:
      DevError
*/
DLL_EXPORT int shutdown_usb();

/* ===================== Device Information ===================== */

/*
   Description:
       Returns the pixel count of the detector.

   Parameters:
       dev (void*) - Device handle.

   Returns:
       uint16_t : Pixel count.
*/
DLL_EXPORT uint16_t getPixelCount(void *dev);

/*
   Description:
       Returns the device serial number.

   Parameters:
       dev (void*) - Device handle.

   Returns:
       const char* : Null-terminated string.
*/
DLL_EXPORT const char* getSerialNumber(void *dev);

/*
   Description:
       Returns pointer to wavelength coefficients.
       Similar to getCoeffs_array()

   Parameters:
       dev (void*) - Device handle.

   Returns:
       const double* : Array of 4 coefficients.
*/
DLL_EXPORT const double* getCoeffs(void *dev);

/*
   Description:
       Copies wavelength coefficients into user-provided buffer.
       Similar to getCoeffs()

   Parameters:
       dev (void*) - Device handle.
       coeffs_buffer (double*) - Output array for 4 doubles.

   Returns:
       DevError
*/
DLL_EXPORT int getCoeffs_array(void *dev, double *coeffs_buffer);

/*
   Description:
       Returns current detector gain setting.

   Parameters:
       dev (void*) - Device handle.

   Returns:
       uint8_t : Gain value.
*/
DLL_EXPORT uint8_t getCurrentGain(void *dev);

/*
   Description:
       Returns model name of the device.

   Parameters:
       dev (void*) - Device handle.

   Returns:
       const char* : Null-terminated string.
*/
DLL_EXPORT const char* getModel(void *dev);

/*
   Description:
       Returns the integration time (exposure duration) currently set for the device
       in milliseconds. Controls how long the spectrometer collects light per measurement.

   Parameters:
       dev (void*) - Device handle obtained from get_device or get_device_with_wavelength.

   Returns:
       uint32_t : Integration time in milliseconds.
*/
DLL_EXPORT uint32_t getIntegrationTime(void *dev);

/* 
   Description:
      Returns current Xtiming mode setting.

   Parameters:
      dev (void*) - Device handle

   Returns:
      uint8_t : Timing mode (1–3)
*/
DLL_EXPORT uint8_t getXTiming(void *dev);

/*
   Description:
      Returns smoothing level applied to spectral data.

   Parameters:
      dev (void*) - Device handle

   Returns:
      uint8_t : Smooth level (0–4)
*/
DLL_EXPORT uint8_t getSmooth(void *dev);

/*
   Description:
      Returns number of scans averaged per measurement.

   Parameters:
      dev (void*) - Device handle

   Returns:
      uint32_t : Number of scans averaged
*/
DLL_EXPORT uint32_t getScansToAvg(void *dev);

/*
   Description:
       Returns temperature compensation status.

   Parameters:
       dev (void*) - Device handle.

   Returns:
       uint8_t : 0 = off, 1 = on.
*/
DLL_EXPORT uint8_t getTemperatureCompensation(void *dev);

/*
   Description:
       Returns trigger mode setting.

   Parameters:
       dev (void*) - Device handle.

   Returns:
       uint8_t : Trigger mode.
*/
DLL_EXPORT uint8_t getTrigger(void *dev);

/*
   Description:
       Returns full device identification string.

   Parameters:
       dev (void*) - Device handle.

   Returns:
       const char* : Null-terminated string.
*/
DLL_EXPORT const char* getFullDeviceID(void *dev);


/*
   Description:
       Checks whether the connected device supports the ZAP feature.

   Parameters:
       dev (void*) - Device handle.

   Returns:
       int : 0 = not supported, 1 = supported.
*/
DLL_EXPORT int is_zapFeatureAvailable(void *dev);


/* ===================== Spectral Acquisition ===================== */

/*
   Description:
       Retrieves calibrated wavelength values for each pixel. Used as the X-axis for spectra.

   Parameters:
       dev (void*) - Device handle.
       output_buffer (double*) - Preallocated array for wavelength values.

   Returns:
       DevError
*/
DLL_EXPORT int getSpectrum_X(void *dev, double *output_buffer);

/*
   Description:
       Retrieves raw intensity spectrum (Y values) for the device.
       Intensity includes any device-applied gain or smoothing.

   Parameters:
       dev (void*) - Device handle.
       output_buffer (double*) - Preallocated array for intensity values.

   Returns:
       DevError
*/
DLL_EXPORT int getSpectrum_Y(void *dev, double *output_buffer);

/*
   Description:
       Retrieves multiple spectra in burst/FIFO mode. Used for high-speed acquisition.
       Only supported on compatible devices.

   Parameters:
       dev (void*) - Device handle.
       output_buffer (uint16_t*) - Preallocated buffer for burst_count (128) × pixel_count.

   Returns:
       DevError
*/
DLL_EXPORT int getBurstFifo_Y(void *dev, uint16_t *output_buffer);



/* ===================== Set Device Configuration ===================== */

/*
   Description:
       Sets multiple acquisition parameters in one call:
       integration time, averaging, smoothing, timing mode, and temperature compensation.

   Parameters:
       dev (void*) - Device handle.
       inttime (uint32_t) - Integration time (ms).
       scansavg (uint32_t) - Number of scans to average.
       smooth (uint8_t) - Smoothing level (0–4).
       xtiming (uint8_t) - XTiming mode (1–3).
       temp_comp (uint8_t) - Enable/disable temperature compensation.
       clear (uint8_t) - Reset first scan after settings change.

   Returns:
       DevError
*/
DLL_EXPORT int setParams(void *dev, uint32_t inttime, uint32_t scansavg,
                         uint8_t smooth, uint8_t xtiming,
                         uint8_t temp_comp, uint8_t clear);

/*
   Description:
       Sets integration time (exposure duration) for the device.

   Parameters:
       dev (void*) - Device handle.
       int_time (uint32_t) - Integration time (ms).

   Returns:
       DevError
*/
DLL_EXPORT int setIntegrationTime(void *dev, uint32_t int_time);

/*
   Description:
       Sets XTiming acquisition mode to balance speed vs signal quality.

   Parameters:
       dev (void*) - Device handle.
       x_timing (uint8_t) - Timing mode (1–3).

   Returns:
       DevError
*/
DLL_EXPORT int setXTiming(void *dev, uint8_t x_timing);

/*
   Description:
       Sets smoothing level to reduce spectral noise (0 = none, 4 = max).

   Parameters:
       dev (void*) - Device handle.
       x_smooth (uint8_t) - Smoothing level.

   Returns:
       DevError
*/
DLL_EXPORT int setSmooth(void *dev, uint8_t x_smooth);

/*
   Description:
       Sets the number of scans to average per measurement for noise reduction.

   Parameters:
       dev (void*) - Device handle.
       scans_to_avg (uint32_t) - Number of scans.

   Returns:
       DevError
*/
DLL_EXPORT int setScansToAvg(void *dev, uint32_t scans_to_avg);

/*
   Description:
       Enables or disables temperature compensation for spectral drift correction.

   Parameters:
       dev (void*) - Device handle.
       temp_comp (uint8_t) - 0 = off, 1 = on.

   Returns:
       DevError
*/
DLL_EXPORT int setTemperatureCompensation(void *dev, uint8_t temp_comp);

/*
   Description:
       Temporarily adjusts detector gain (ZAP2 devices only). For short-term gain changes.

   Parameters:
       dev (void*) - Device handle.
       gain_value (int) - Gain level.

   Returns:
       DevError
*/
DLL_EXPORT int setTemporary_gain(void *dev, int gain_value);

/*
   Description:
       Temporarily adjusts baseline offset (ZAP2 devices only). Zeroes dark level before acquisition.

   Parameters:
       dev (void*) - Device handle.
       baseline_count (int) - Baseline offset.

   Returns:
       DevError
*/
DLL_EXPORT int setTemporary_baseline(void *dev, int baseline_count);

/*
   Description:
       Sets external trigger mode for synchronized measurements.

   Parameters:
       dev (void*) - Device handle.
       trigger (uint8_t) - Trigger mode.

   Returns:
       DevError
*/
DLL_EXPORT int setTrigger(void *dev, uint8_t trigger);


/* ===================== Spectral Calculations ===================== */

/*
   Description:
       Computes dark-subtracted scope spectrum.

   Parameters:
       spectrometerWavelength (double*) - Wavelength array.
       rawDarkData (double*) - Dark spectrum.
       rawSampleData (double*) - Sample spectrum.
       inputDataSize (size_t) - Number of pixels.
       output_buffer (double*) - Output spectrum.

   Returns:
       DevError
*/
DLL_EXPORT int getScopeY(const double* spectrometerWavelength,
                         const double* rawDarkData,
                         const double* rawSampleData,
                         size_t inputDataSize,
                         double* output_buffer);


/*
   Description:
       Computes transmission spectrum (sample/dark/reference).

   Parameters:
       spectrometerWavelength (double*)
       rawDarkDataY (double*)
       rawRefeDataY (double*)
       rawSampleDataY (double*)
       length (size_t)
       output_buffer (double*)

   Returns:
       DevError
*/
DLL_EXPORT int getTransmissionY(const double* spectrometerWavelength,
                                const double* rawDarkDataY,
                                const double* rawRefeDataY,
                                const double* rawSampleDataY,
                                size_t inputDataSize,
                                double* output_buffer);


/*
   Description:
       Computes absorbance spectrum.

   Parameters:
       spectrometerWavelength (double*)
       rawDarkDataY (double*)
       rawRefeDataY (double*)
       rawSampleDataY (double*)
       inputDataSize (size_t)
       output_buffer (double*)

   Returns:
       DevError
*/
DLL_EXPORT int getAbsorbanceY(const double* spectrometerWavelength,
                             const double* rawDarkDataY,
                             const double* rawRefeDataY,
                             const double* rawSampleDataY,
                             size_t length,
                             double* output_buffer);

/*
   Description:
       Loads .CAL calibration file for spectrum conversion.

   Parameters:
       path (const char*) - File path.
       calX, calY (double*) - Preallocated arrays.
       maxSize (size_t) - Max entries.
       calibrationSize (size_t*) - Actual entries loaded.
       calibrationIntegrationTime (int*) - Integration time.

   Returns:
       DevError
*/
DLL_EXPORT int loadCALFile(
    const char* path,
    double* calX,
    double* calY,
    size_t maxSize,
    size_t* calibrationSize,
    uint32_t* calibrationIntegrationTime
) ;


/*
   Description:
       Converts raw spectral data into optical power (Watts per wavelength). 
       Supports aperture scaling and takes integration time into account.

   Parameters:
       spectrometerWavelength (double*) - Wavelength array for each pixel.
       rawSampleDataY (double*) - Raw intensity spectrum of the sample (Dark not subtracted).
       rawDarkDataY (double*) - Dark spectrum to subtract from the sample.
       inputDataSize (size_t) - Number of pixels in the input arrays.
       integrationTimeMs (uint8_t) - Integration time of the raw sample in milliseconds.
       calX (const double*) - Calibration X values (wavelengths) from calibration file.
       calY (const double*) - Calibration Y values (corresponding power) from calibration file.
       calSize (size_t) - Number of points in the calibration arrays.
       calIntegrationTime (int) - Integration time used when the calibration file was created.
       aperturePercentage (double) - Fraction of the aperture to account for light collection.
       output_buffer (double*) - Preallocated array to receive the computed Watts spectrum.

   Returns:
       DevError
*/
DLL_EXPORT int getWattsY(
    const double* spectrometerWavelength,
    const double* rawSampleDataY,
    const double* rawDarkDataY,
    size_t inputDataSize,
    uint32_t integrationTimeMs,

    const double* calX,
    const double* calY,
    size_t calSize,
    uint32_t calIntegrationTime,

    double aperturePercentage,
    double* output_buffer
);


/*
   Description:
       Converts Watts spectrum to lumens.

   Parameters:
       spectrometerWavelength (double*) - Wavelength array for each pixel.
       wattsDataY (double*) - Spectrum in Watts for each pixel.
       inputDataSize (size_t) - Number of pixels in input arrays.
       output_wavelength (double*) - Preallocated array for output wavelengths.
       output_buffer (double*) - Preallocated array for lumen values.
       output_buffer_size (size_t*) - Size of output arrays; updated with actual values written.

   Returns:
       DevError
*/
DLL_EXPORT int getLumenY(
    const double* spectrometerWavelength,
    const double* wattsDataY,
    size_t inputDataSize,
    double* output_wavelength,
    double* output_buffer,
    size_t* output_buffer_size
);

/*
   Description:
       Computes PAR (Photosynthetically Active Radiation) spectrum from Watts.

   Parameters:
       spectrometerWavelength (double*) - Wavelength array for each pixel.
       wattsDataY (double*) - Spectrum in Watts for each pixel.
       inputDataSize (size_t) - Number of pixels in input arrays.
       output_wavelength (double*) - Preallocated array for output wavelengths.
       output_buffer (double*) - Preallocated array for PAR values.
       output_buffer_size (size_t*) - Size of output arrays; updated with actual values written.

   Returns:
       DevError
*/
DLL_EXPORT int getParY(
    const double* spectrometerWavelength,
    const double* wattsDataY,
    size_t inputDataSize,
    double* output_wavelength,
    double* output_buffer,
    size_t* output_buffer_size
);

/*
   Description:
       Performs linear interpolation of Y values over specified X range.

   Parameters:
       inputX (double*) - Input X array.
       inputY (double*) - Input Y array.
       inputLength (size_t) - Number of input points.
       startX (double) - Start of interpolation range.
       endX (double) - End of interpolation range.
       stepX (double) - Step size for output X values.
       outputX (double*) - Preallocated array to receive interpolated X values.
       outputY (double*) - Preallocated array to receive interpolated Y values.
       outputLength (size_t*) - Pointer to size variable; updated with number of points written.

   Returns:
       DevError
*/
DLL_EXPORT int interpolateLinear(
    const double* inputX,
    const double* inputY,
    size_t inputLength,
    double startX,
    double endX,
    double stepX,
    double* outputX,
    double* outputY,
    size_t* outputLength
);


/* ===================== Version ===================== */

/*
   Description:
       Returns the version string of the DLL.

   Parameters:
       None

   Returns:
       const char* - Null-terminated version string.
*/
DLL_EXPORT const char* get_version(void);


#ifdef __cplusplus
}
#endif

#endif // STELLARNET_API_H
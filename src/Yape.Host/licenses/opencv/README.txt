OpenCV in yape (Windows x64)
============================

yape stitches panoramas with OpenCV through OpenCvSharp. Both ship in one native library, OpenCvSharpExtern.dll,
from the NuGet package OpenCvSharp4.runtime.win 4.13.0.20261107 (built by the OpenCvSharp project from OpenCV
4.13.0 and opencv_contrib 4.13.0, linked statically). OpenCV's FFmpeg plugin (opencv_videoio_ffmpeg*.dll, video
input/output) is NOT shipped: yape reads no video.

Its contents were taken from OpenCV's own build report inside the library (cv::getBuildInformation) and from the
identification strings the libraries embed. Each license text here was fetched from the project itself, at the
version in the library where the project tags its releases.

Component                      Version     License                         File
-----------------------------  ----------  ------------------------------  -----------------------------------------
OpenCV                         4.13.0      Apache-2.0                      OpenCV-4.13.0-LICENSE.txt
opencv_contrib                 4.13.0      Apache-2.0                      opencv_contrib-4.13.0-LICENSE.txt
OpenCvSharp                    4.13.0      Apache-2.0                      OpenCvSharp-LICENSE.txt
zlib                           1.3.1       Zlib                            zlib-1.3.1-LICENSE.txt
libjpeg-turbo                  3.1.3       IJG, BSD-3-Clause, Zlib         libjpeg-turbo-3.1.3-LICENSE.md, -README.ijg.txt
libwebp (and sharpyuv)         1.6.0       BSD-3-Clause + patent grant     libwebp-1.6.0-COPYING.txt, -PATENTS.txt
libpng                         1.6.55      libpng-2.0                      libpng-1.6.55-LICENSE.txt
libtiff                        4.7.1       libtiff                         libtiff-4.7.1-LICENSE.md
OpenJPEG                       2.5.3       BSD-2-Clause                    OpenJPEG-2.5.3-LICENSE.txt
OpenEXR (IlmImf, OpenCV copy)  2.3.0       BSD-3-Clause                    OpenEXR-2.3.0-LICENSE.txt
protobuf (OpenCV copy)         3.19.1      BSD-3-Clause                    protobuf-3.19.1-LICENSE.txt
flatbuffers (OpenCV copy)      25.9.23     Apache-2.0                      flatbuffers-LICENSE.txt
Intel ITT (ittnotify)          3.25.4      BSD-3-Clause (of GPL/BSD dual)  Intel-ITT-ittnotify-LICENSE.txt
Intel IPP ICV + IW             2022.2.0    Intel Simplified Software Lic.  Intel-IPP-ICV-2022.2.0-EULA.txt
Tesseract                      (vcpkg)     Apache-2.0                      Tesseract-LICENSE.txt
Leptonica                      (vcpkg)     BSD-2-Clause-style              Leptonica-LICENSE.txt
libcurl (Windows Schannel TLS) 8.18.0      curl                            curl-8.18.0-COPYING.txt
libarchive                     (vcpkg)     BSD-2-Clause                    libarchive-COPYING.txt
bzip2                          (vcpkg)     bzip2-1.0.6                     bzip2-COPYING.txt
liblzma (XZ Utils)             (vcpkg)     0BSD                            liblzma-COPYING.0BSD.txt
zstd                           (if linked) BSD-3-Clause                    zstd-LICENSE.txt
brotli                         (if linked) MIT                             brotli-LICENSE.txt

"(vcpkg)": linked by OpenCvSharp from vcpkg (builtin-baseline 1e199d32ad53aab1defda61ce41c380302e3f95c); the
library doesn't say which version, so the license is the project's current one. "(if linked)": their names appear
in the library, but possibly only as libcurl's option strings; included in case.

Non-free algorithms: this OpenCV build has OPENCV_ENABLE_NONFREE on, so opencv_contrib's xfeatures2d includes
algorithms that are patented in some countries (SURF among them). Their code is under the licenses above, but a
patent licence is a separate matter. yape never calls them: the stitcher uses ORB features.

The Linux runtime (OpenCvSharp4.official.runtime.linux-x64) is built differently (FFmpeg and more, statically);
its notices are to be assembled before a Linux release.

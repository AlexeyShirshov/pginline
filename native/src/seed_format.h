/* Shared PostgreSQL 17 seed format checks. Include after postgres.h and
 * the matching generated PostgreSQL headers. No OS-specific file I/O. */
#ifndef PGINLINE_SEED_FORMAT_H
#define PGINLINE_SEED_FORMAT_H

#include "access/xlog_internal.h"
#include "catalog/catversion.h"
#include "catalog/pg_control.h"
#include "port/pg_crc32c.h"

static inline pg_crc32c seed_control_crc(const ControlFileData *control)
{
    pg_crc32c crc;
    INIT_CRC32C(crc);
    COMP_CRC32C(crc, control, offsetof(ControlFileData, crc));
    FIN_CRC32C(crc);
    return crc;
}

static inline bool seed_control_valid(const ControlFileData *control)
{
    return control->pg_control_version == PG_CONTROL_VERSION &&
        control->catalog_version_no == CATALOG_VERSION_NO &&
        control->state == DB_SHUTDOWNED && control->minRecoveryPoint == 0 &&
        control->backupStartPoint == 0 && !control->backupEndRequired &&
        control->blcksz == BLCKSZ && control->xlog_blcksz == XLOG_BLCKSZ &&
        IsValidWalSegSize(control->xlog_seg_size) &&
        control->system_identifier != 0 &&
        EQ_CRC32C(control->crc, seed_control_crc(control));
}

static inline bool seed_wal_name(const char *name)
{
    return strlen(name) == 24 && strspn(name, "0123456789ABCDEF") == 24;
}

static inline void seed_checkpoint_name(const ControlFileData *control, char *name)
{
    XLogSegNo checkpoint_seg;
    XLByteToSeg(control->checkPoint, checkpoint_seg, control->xlog_seg_size);
    XLogFileName(name, control->checkPointCopy.ThisTimeLineID,
                 checkpoint_seg, control->xlog_seg_size);
}

/* An entirely zero preallocated segment header is not a WAL page.
 * Validate the physical segment identity before modifying the sysid. */
static inline bool seed_rewrite_header(XLogLongPageHeaderData *header,
    const ControlFileData *control, const char *name, const char *checkpoint,
    uint64 new_id, bool *write_header)
{
    XLogLongPageHeaderData zero;
    memset(&zero, 0, sizeof(zero));
    *write_header = false;
    if (memcmp(header, &zero, sizeof(zero)) == 0)
        return strcmp(name, checkpoint) != 0;
    if (header->std.xlp_magic != XLOG_PAGE_MAGIC ||
        !(header->std.xlp_info & XLP_LONG_HEADER) ||
        header->xlp_sysid != control->system_identifier ||
        header->xlp_seg_size != control->xlog_seg_size ||
        header->xlp_xlog_blcksz != XLOG_BLCKSZ)
        return false;
    TimeLineID tli;
    XLogSegNo segno;
    XLogFromFileName(name, &tli, &segno, control->xlog_seg_size);
    if (header->std.xlp_tli != tli ||
        header->std.xlp_pageaddr != segno * (uint64)control->xlog_seg_size)
        return false;
    header->xlp_sysid = new_id;
    *write_header = true;
    return true;
}
#endif

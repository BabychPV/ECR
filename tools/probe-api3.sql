SET NOCOUNT ON; SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED; SET LOCK_TIMEOUT 2000;
PRINT '#REQ';
SELECT r.session_id s, s.host_process_id hpid, DB_NAME(r.database_id) db, r.command cmd, r.status st, ISNULL(r.wait_type,'-') wt, r.wait_time wms,
       r.blocking_session_id b, r.total_elapsed_time ms, r.cpu_time cpu, r.open_transaction_count tr,
       g.requested_memory_kb rq, g.granted_memory_kb gr, g.wait_time_ms gw, LEFT(r.wait_resource,60) res,
       ISNULL(OBJECT_NAME(t.objectid,t.dbid),'-') obj, r.statement_start_offset/2 pos,
       LEFT(REPLACE(REPLACE(REPLACE(SUBSTRING(t.text, r.statement_start_offset/2+1, 400),CHAR(10),' '),CHAR(13),' '),'  ',''),170) q
FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id=r.session_id
LEFT JOIN sys.dm_exec_query_memory_grants g ON g.session_id=r.session_id
OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
WHERE s.is_user_process=1 AND r.session_id<>@@SPID AND ISNULL(t.text,'') NOT LIKE '%PASSWORD%' ORDER BY r.total_elapsed_time DESC;
PRINT '#TRAN';
SELECT session_id s, host_process_id hpid, DB_NAME(database_id) db, status st, open_transaction_count tr, DATEDIFF(second,last_request_end_time,GETDATE()) idle_s
FROM sys.dm_exec_sessions WHERE is_user_process=1 AND open_transaction_count>0 AND last_request_start_time<DATEADD(second,-8,GETDATE());
PRINT '#GRANT';
SELECT resource_semaphore_id id, target_memory_kb/1024 target, available_memory_kb/1024 avail, granted_memory_kb/1024 granted, grantee_count n, waiter_count w,
       timeout_error_count te, forced_grant_count fg FROM sys.dm_exec_query_resource_semaphores WHERE pool_id=2;
PRINT '#GATE';
SELECT name, max_count mx, active_count act, waiter_count w, threshold thr FROM sys.dm_exec_query_optimizer_memory_gateways WHERE pool_id=2;
PRINT '#MEM';
SELECT p.process_physical_memory_low plow, p.process_virtual_memory_low vlow, p.physical_memory_in_use_kb/1024 inuse, i.committed_kb/1024 comm, i.committed_target_kb/1024 target,
       m.available_physical_memory_kb/1024 osavail, m.system_memory_state_desc st FROM sys.dm_os_process_memory p CROSS JOIN sys.dm_os_sys_info i CROSS JOIN sys.dm_os_sys_memory m;
SELECT name, clock_hand hand, clock_status st, rounds_count rounds, removed_all_rounds_count removed FROM sys.dm_os_memory_cache_clock_hands WHERE name IN ('SQL Plans','Object Plans');
SELECT name, entries_count n, pages_kb/1024 mb FROM sys.dm_os_memory_cache_counters WHERE name IN ('SQL Plans','Object Plans');
SELECT TOP 5 type, SUM(pages_kb)/1024 mb FROM sys.dm_os_memory_clerks GROUP BY type ORDER BY 2 DESC;
PRINT '#WAITS';
SELECT wait_type, waiting_tasks_count n, wait_time_ms ms, max_wait_time_ms mx FROM sys.dm_os_wait_stats
WHERE wait_type IN ('RESOURCE_SEMAPHORE','RESOURCE_SEMAPHORE_QUERY_COMPILE','SOS_SCHEDULER_YIELD','THREADPOOL','LCK_M_X','LCK_M_S','LCK_M_SCH_M','LCK_M_SCH_S','PAGEIOLATCH_SH','WRITELOG','CMEMTHREAD');
PRINT '#PROC';
SELECT DB_NAME(database_id) db, OBJECT_NAME(object_id,database_id) p, CONVERT(char(8),cached_time,108) cached, execution_count n, last_elapsed_time/1000 last_ms, max_elapsed_time/1000 max_ms
FROM sys.dm_exec_procedure_stats WHERE OBJECT_NAME(object_id,database_id) LIKE 'usp[_]Generate%' AND database_id>4;

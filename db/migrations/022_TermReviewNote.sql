-- 限定提示随核准关系管理。新增列后另行编译插入语句，支持整批执行。
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF COL_LENGTH('dbo.VerifiedIndexTerm','ReviewNote') IS NULL
 ALTER TABLE dbo.VerifiedIndexTerm ADD ReviewNote nvarchar(500) NULL;
DECLARE @term nvarchar(150)=N'重于胎龄的婴儿，其他的',
        @path nvarchar(600)=N'Heavy-for-dates NEC (fetus or infant)',
        @url nvarchar(2048)=N'https://icd.who.int/browse10/2019/en/GetConcept?ConceptId=P07',
        @note nvarchar(500)=N'核对胎龄与出生体重。出生体重≥4500克或存在糖尿病母亲婴儿综合征（含妊娠糖尿病）时不适用本项。';
EXEC sys.sp_executesql N'
 INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly,ReviewNote)
 SELECT @t,@p,@u,0,@n WHERE NOT EXISTS
 (SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=@t AND EnglishPath=@p);',
 N'@t nvarchar(150),@p nvarchar(600),@u nvarchar(2048),@n nvarchar(500)',@term,@path,@url,@note;
COMMIT;

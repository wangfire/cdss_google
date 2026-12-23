-- 词义依据 https://dict.revised.moe.edu.tw/dictView.jsp?ID=6719&la=0&powerMode=0
-- 疾管署手册核对犬布氏桿菌与 B. canis。限定完整诊断，不扩展接触史或动物宿主词。
INSERT dbo.VerifiedIndexTerm(Term, EnglishPath, SourceUrl, BroaderOnly, ReviewNote)
SELECT N'狗布氏菌病', N'Brucella, brucellosis (infection)>canis',
       N'https://www.cdc.gov.tw/En/Category/MPage/mGPFl-9fPl_YdulqBOJNXQ', 0,
       N'“狗”按犬种名称核对，请确认指犬布氏菌分型。仅有犬接触史或描述动物患病不能据此判定人感染的菌种。'
WHERE NOT EXISTS (SELECT 1 FROM dbo.VerifiedIndexTerm
                  WHERE Term=N'狗布氏菌病' AND EnglishPath=N'Brucella, brucellosis (infection)>canis');
